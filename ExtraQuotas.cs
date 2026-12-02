using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

static partial class Quotas
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static Reading lastMuse;
    static string lastMuseAccount;

    static async Task<object> UsageRequest(string url, object body, string token = null)
    {
        using (var request = new HttpRequestMessage(HttpMethod.Post, url))
        {
            request.Headers.Add("Connect-Protocol-Version", "1");
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json");
            using (var response = await Http.SendAsync(request))
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    return null;
                response.EnsureSuccessStatusCode();
                return Json(await response.Content.ReadAsStringAsync());
            }
        }
    }

    static async Task<Reading> Cursor()
    {
        const string dashboard = "https://api2.cursor.sh/aiserver.v1.DashboardService/";
        var config = Env("XDG_CONFIG_HOME") ?? Path.Combine(Home, ".config");
        var desktop = ReadCursorDesktopToken(Path.Combine(Roaming, "Cursor", "User", "globalStorage", "state.vscdb"));
        var tokens = new[]
        {
            CursorCliToken(Path.Combine(Roaming, "Cursor")),
            CursorCliToken(Path.Combine(config, "cursor")),
            CursorCliToken(Path.Combine(Home, ".cursor")),
            UnsealCursorDesktopToken(desktop)
        };
        foreach (var token in tokens.Where(t => !string.IsNullOrEmpty(t) && t.StartsWith("eyJ", StringComparison.Ordinal)).Distinct())
        {
            var result = await UsageRequest(dashboard + "GetCurrentPeriodUsage", new { }, token);
            if (result == null) continue;
            var extra = await Task.WhenAll(
                OptionalCursorUsage(dashboard + "GetPlanInfo", token),
                OptionalCursorUsage(dashboard + "GetSandUsageStatus", token));
            return ParseCursor(result, Get(extra[0], "planInfo"), extra[1]);
        }
        return new Reading { Detail = "Sign in with cursor-agent login, then refresh." };
    }

    static string CursorCliToken(string directory)
    {
        var file = Path.Combine(directory, "auth.json");
        if (!File.Exists(file)) return null;
        try
        {
            var auth = Json(File.ReadAllText(file));
            if (Str(Get(auth, "storedIn")) != "os-secret-store") return Str(Get(auth, "accessToken"));
            var protectedFile = Path.Combine(directory, "auth.dpapi");
            if (!File.Exists(protectedFile)) return null;
            var wrapped = Json(File.ReadAllText(protectedFile));
            var blob = Str(Get(wrapped, "dpapi"));
            if (Num(Get(wrapped, "version")) != 1 || string.IsNullOrEmpty(blob)) return null;
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(blob), null, DataProtectionScope.CurrentUser);
            try { return Str(Get(Json(Encoding.UTF8.GetString(bytes)), "accessToken")); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        catch (Exception) { return null; }
    }

    static string ReadCursorDesktopToken(string file)
    {
        if (!File.Exists(file)) return null;
        IntPtr db = IntPtr.Zero;
        IntPtr statement = IntPtr.Zero;
        try
        {
            const string select = "SELECT value FROM ItemTable WHERE key = 'cursorAuth/accessToken'";
            if (sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out db, 1, IntPtr.Zero) != 0 ||
                sqlite3_prepare_v2(db, select, -1, out statement, IntPtr.Zero) != 0 || sqlite3_step(statement) != 100)
                return null;
            return Marshal.PtrToStringAnsi(sqlite3_column_text(statement, 0));
        }
        catch (DllNotFoundException) { return null; }
        finally
        {
            if (statement != IntPtr.Zero) sqlite3_finalize(statement);
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, string sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);

    static string UnsealCursorDesktopToken(string token)
    {
        const string prefix = "cursor-safe-storage:v1:";
        if (token == null || !token.StartsWith(prefix, StringComparison.Ordinal)) return token;
        try
        {
            var localState = Json(File.ReadAllText(Path.Combine(Roaming, "Cursor", "Local State")));
            var wrapped = Convert.FromBase64String(Str(Get(Get(localState, "os_crypt"), "encrypted_key")) ?? "");
            var payload = Convert.FromBase64String(token.Substring(prefix.Length));
            if (wrapped.Length <= 5 || Encoding.ASCII.GetString(wrapped, 0, 5) != "DPAPI" ||
                payload.Length <= 31 || Encoding.ASCII.GetString(payload, 0, 3) != "v10") return null;
            var key = ProtectedData.Unprotect(wrapped.Skip(5).ToArray(), null, DataProtectionScope.CurrentUser);
            try { return DecryptCursorToken(key, payload); }
            finally { Array.Clear(key, 0, key.Length); }
        }
        catch (Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AuthenticatedCipherInfo
    {
        public int Size, Version;
        public IntPtr Nonce;
        public int NonceLength;
        public IntPtr AuthData;
        public int AuthDataLength;
        public IntPtr Tag;
        public int TagLength;
        public IntPtr MacContext;
        public int MacContextLength, AssociatedDataLength;
        public ulong DataLength;
        public int Flags;
    }

    static string DecryptCursorToken(byte[] key, byte[] payload)
    {
        IntPtr algorithm = IntPtr.Zero;
        IntPtr handle = IntPtr.Zero;
        var pinned = GCHandle.Alloc(payload, GCHandleType.Pinned);
        var cipher = payload.Skip(15).Take(payload.Length - 31).ToArray();
        var plaintext = new byte[cipher.Length];
        try
        {
            var mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
            if (BCryptOpenAlgorithmProvider(out algorithm, "AES", null, 0) != 0 ||
                BCryptSetProperty(algorithm, "ChainingMode", mode, mode.Length, 0) != 0 ||
                BCryptGenerateSymmetricKey(algorithm, out handle, IntPtr.Zero, 0, key, key.Length, 0) != 0)
                return null;
            var auth = new AuthenticatedCipherInfo
            {
                Size = Marshal.SizeOf(typeof(AuthenticatedCipherInfo)), Version = 1,
                Nonce = IntPtr.Add(pinned.AddrOfPinnedObject(), 3), NonceLength = 12,
                Tag = IntPtr.Add(pinned.AddrOfPinnedObject(), payload.Length - 16), TagLength = 16
            };
            int written;
            return BCryptDecrypt(handle, cipher, cipher.Length, ref auth, IntPtr.Zero, 0, plaintext, plaintext.Length,
                out written, 0) == 0 ? Encoding.UTF8.GetString(plaintext, 0, written) : null;
        }
        finally
        {
            Array.Clear(plaintext, 0, plaintext.Length);
            if (handle != IntPtr.Zero) BCryptDestroyKey(handle);
            if (algorithm != IntPtr.Zero) BCryptCloseAlgorithmProvider(algorithm, 0);
            pinned.Free();
        }
    }

    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    static extern int BCryptOpenAlgorithmProvider(out IntPtr algorithm, string name, string implementation, int flags);
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    static extern int BCryptSetProperty(IntPtr handle, string property, byte[] value, int length, int flags);
    [DllImport("bcrypt.dll")]
    static extern int BCryptGenerateSymmetricKey(IntPtr algorithm, out IntPtr key, IntPtr storage, int storageLength,
        byte[] secret, int secretLength, int flags);
    [DllImport("bcrypt.dll")]
    static extern int BCryptDecrypt(IntPtr key, byte[] input, int length, ref AuthenticatedCipherInfo info,
        IntPtr iv, int ivLength, [Out] byte[] output, int outputLength, out int written, int flags);
    [DllImport("bcrypt.dll")]
    static extern int BCryptDestroyKey(IntPtr key);
    [DllImport("bcrypt.dll")]
    static extern int BCryptCloseAlgorithmProvider(IntPtr algorithm, int flags);

    static async Task<object> OptionalCursorUsage(string url, string token)
    {
        try { return await UsageRequest(url, new { }, token); }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    static Reading ParseCursor(object result, object info, object shared)
    {
        var reading = new Reading { Detail = Str(Get(shared, "cursorPlanName")) ?? Str(Get(info, "planName")) };
        var plan = Get(result, "planUsage");
        var reset = Unix(Get(result, "billingCycleEnd"), true);
        string period = Str(Get(info, "includedUsagePeriod"));
        bool weekly = period == "INCLUDED_USAGE_PERIOD_WEEKLY";
        bool unified = Equals(Get(shared, "isUnified"), true) ||
            Str(Get(shared, "billingBrand")) == "SAND_BILLING_BRAND_GROK";
        var sharedReset = Iso(Get(shared, "nextResetTimestampUtc"));
        var sharedUsed = Num(Get(shared, "usagePercent"));
        if (unified || weekly)
        {
            if (Equals(Get(shared, "hasNonZeroIncludedLimit"), true) && sharedReset.HasValue && sharedUsed.HasValue)
                reading.Add("Shared weekly usage", 100 - sharedUsed, sharedReset, "Weekly");
            else if (weekly && !Equals(Get(shared, "hasNonZeroIncludedLimit"), false))
                reading.Add("Weekly included usage", 100 - Num(Get(plan, "totalPercentUsed")), reset, "Weekly");
        }
        else
        {
            bool monthly = period == "INCLUDED_USAGE_PERIOD_MONTHLY";
            reading.Add(monthly ? "Cursor models · monthly" : "Cursor models",
                100 - Num(Get(plan, "autoPercentUsed")), reset, monthly ? "Cursor / mo" : "Cursor AI");
            reading.Add(monthly ? "Other models · monthly" : "Other models",
                100 - Num(Get(plan, "apiPercentUsed")), reset, monthly ? "Other / mo" : "Other AI");
            reading.Add(monthly ? "Monthly included usage" : "Billing cycle",
                100 - Num(Get(plan, "totalPercentUsed")), reset, monthly ? "Monthly" : "Cycle");
            if (Equals(Get(shared, "hasNonZeroIncludedLimit"), true) && sharedReset.HasValue)
                reading.Add("Grok Bot · weekly", 100 - sharedUsed, sharedReset, "Grok weekly");
        }
        if (reading.Limits.Count == 0) reading.Detail = "Cursor returned no subscription limits.";
        return reading;
    }

    static async Task<Reading> Devin()
    {
        var data = Env("XDG_DATA_HOME") ?? Path.Combine(Home, ".local", "share");
        var file = new[] { Path.Combine(Roaming, "devin", "credentials.toml"), Path.Combine(data, "devin", "credentials.toml") }
            .FirstOrDefault(File.Exists);
        if (file == null) return new Reading { Detail = "Sign in with Devin Desktop or devin auth login." };
        string credentials = File.ReadAllText(file);
        var key = TomlString(credentials, "windsurf_api_key");
        var url = TomlString(credentials, "api_server_url").TrimEnd('/');
        if (string.IsNullOrEmpty(key) || (url != "https://server.codeium.com" && url != "https://server.devin.ai"))
            return new Reading { Detail = "Devin sign-in does not identify a supported usage server." };
        var exe = FindExe("devin");
        if (exe == null) return new Reading { Detail = "Install Devin CLI to check account limits." };
        var version = Regex.Match(await Command(exe, "version"), @"\b\d+\.\d+\.\d+\b").Value;
        var result = await UsageRequest(url + "/exa.seat_management_pb.SeatManagementService/GetUserStatus", new
        {
            metadata = new { apiKey = key, ideName = "devin", ideVersion = version, extensionVersion = version, locale = "en" }
        });
        return result == null ? new Reading { Detail = "Devin rejected the saved sign-in. Sign in again." } : ParseDevin(result);
    }

    static string TomlString(string data, string name)
    {
        var match = Regex.Match(data, @"(?m)^[ \t]*" + name + @"[ \t]*=[ \t]*([""'])([^\r\n]+?)\1[ \t]*(?:#[^\r\n]*)?\r?$");
        return match.Groups[2].Value;
    }

    static Reading ParseDevin(object result)
    {
        var status = Get(Get(result, "userStatus"), "planStatus");
        var plan = Get(result, "planInfo") ?? Get(status, "planInfo");
        var reading = new Reading { Detail = Str(Get(plan, "planName")) };
        bool hideDaily = Equals(Get(status, "hideDailyQuota"), true) || Equals(Get(plan, "hideDailyQuota"), true) ||
            string.Equals(reading.Detail, "Max", StringComparison.OrdinalIgnoreCase);
        foreach (var entry in new[] { "daily", "weekly" })
        {
            if (entry == "daily" && hideDaily) continue;
            var reset = Unix(Get(status, entry + "QuotaResetAtUnix"));
            var remaining = Num(Get(status, entry + "QuotaRemainingPercent"));
            if (!remaining.HasValue && reset.HasValue) remaining = 0;
            reading.Add(entry == "daily" ? "Daily" : "Weekly", remaining, reset);
        }
        if (reading.Limits.Count == 0) reading.Detail = "Devin returned no plan limits.";
        return reading;
    }

    static string MuseAccount()
    {
        var config = Env("XDG_CONFIG_HOME") ?? Path.Combine(Home, ".config");
        var path = Env("MUSE_AUTH_PATH") ?? Path.Combine(config, "muse", "auth.json");
        try
        {
            if (!File.Exists(path)) return null;
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(path)));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    static Reading RememberMuse(Reading fresh, string reason, string account)
    {
        if (account != lastMuseAccount || reason != "server_sent_no_usage") lastMuse = null;
        lastMuseAccount = account;
        if (fresh.Limits.Count > 0)
        {
            if (account != null) lastMuse = fresh;
            return fresh;
        }
        if (lastMuse == null) return fresh;
        var cached = new Reading
        {
            Cached = true, Detail = "Last reported " + lastMuse.Checked.ToLocalTime().ToString("g") + " · Muse window inactive."
        };
        cached.Limits.AddRange(lastMuse.Limits.Where(limit => limit.Reset > DateTimeOffset.Now));
        return cached.Limits.Count > 0 ? cached : fresh;
    }

    static void CheckExtraProviders()
    {
        var cursor = ParseCursor(Json(@"{""billingCycleEnd"":""1800000000000"",""planUsage"":{""totalPercentUsed"":40}}"), null, null);
        var usage = Json(@"{""planUsage"":{""totalPercentUsed"":70,""autoPercentUsed"":30,""apiPercentUsed"":90}}");
        var cursorMonthly = ParseCursor(usage, Json(@"{""includedUsagePeriod"":""INCLUDED_USAGE_PERIOD_MONTHLY""}"), null);
        var cursorWeekly = ParseCursor(usage, null, Json(@"{""isUnified"":true,""hasNonZeroIncludedLimit"":true,
            ""usagePercent"":26,""nextResetTimestampUtc"":""2027-01-15T08:00:00Z""}"));
        var devin = ParseDevin(Json(@"{""userStatus"":{""planStatus"":{""weeklyQuotaRemainingPercent"":95,""dailyQuotaResetAtUnix"":""1800000000""}}}"));
        var devinMax = ParseDevin(Json(@"{""planInfo"":{""planName"":""Max""},""userStatus"":{""planStatus"":{
            ""weeklyQuotaRemainingPercent"":60,""dailyQuotaRemainingPercent"":100}}}"));
        var session = new Reading();
        session.Add("5-hour", 52, DateTimeOffset.Now.AddMinutes(-1));
        session.Add("Weekly", 83, DateTimeOffset.Now.AddDays(1));
        RememberMuse(session, null, "test-account");
        var cached = RememberMuse(new Reading(), "server_sent_no_usage", "test-account");
        var changedAccount = RememberMuse(new Reading(), "server_sent_no_usage", "other-account");
        if (cursor.Limits.Count != 1 || cursor.Limits[0].Remaining != 60 ||
            cursorMonthly.Limits.Count != 3 || cursorMonthly.Limits[0].Name != "Cursor models · monthly" ||
            cursorWeekly.Limits.Count != 1 || cursorWeekly.Limits[0].Remaining != 74 || cursorWeekly.Limits[0].SummaryName != "Weekly" ||
            devin.Limits.Count != 2 || devin.Limits[0].Remaining != 0 || devin.Limits[1].Remaining != 95 ||
            devinMax.Limits.Count != 1 || devinMax.Limits[0].Name != "Weekly" ||
            cursor.Limits[0].Reset != devin.Limits[0].Reset ||
            !cached.Cached || cached.Limits.Count != 1 || cached.Limits[0].Name != "Weekly" || changedAccount.Limits.Count != 0)
            throw new InvalidOperationException("Cursor, Devin or Muse check failed.");
    }
}
