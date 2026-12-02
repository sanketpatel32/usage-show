using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

sealed class Limit
{
    public string Name;
    public string SummaryName;
    public double Remaining;
    public DateTimeOffset? Reset;
}

sealed class Reading
{
    public readonly List<Limit> Limits = new List<Limit>();
    public string Detail;
    public bool Cached;
    public DateTimeOffset Checked = DateTimeOffset.Now;

    public void Add(string name, double? remaining, DateTimeOffset? reset, string summaryName = null)
    {
        if (remaining.HasValue && !double.IsNaN(remaining.Value) && !double.IsInfinity(remaining.Value))
            Limits.Add(new Limit { Name = name, SummaryName = summaryName,
                Remaining = Math.Max(0, Math.Min(100, remaining.Value)), Reset = reset });
    }
}

static partial class Quotas
{
    public static readonly string[] Ids = { "codex", "zai", "muse", "antigravity", "cursor", "devin" };
    public static readonly string[] Names = { "Codex", "Z.ai GLM", "Muse Code", "Antigravity", "Cursor", "Devin" };
    static readonly Func<Task<Reading>>[] Read = { Codex, Zai, Muse, Antigravity, Cursor, Devin };
    static readonly DateTimeOffset Epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    static Quotas() { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }

    public static Task<Reading> Fetch(int index)
    {
        return Task.Run(async () =>
        {
            try { return await Read[index](); }
            catch (TimeoutException) { return new Reading { Detail = "Quota check timed out. Try refreshing." }; }
            catch (TaskCanceledException) { return new Reading { Detail = "Quota check timed out. Try refreshing." }; }
            catch (Exception) { return new Reading { Detail = "Quota check failed. Try refreshing." }; }
        });
    }

    static object Json(string raw)
    {
        return new JavaScriptSerializer().DeserializeObject(raw);
    }

    static object Get(object value, string key)
    {
        var fields = value as Dictionary<string, object>;
        object result;
        return fields != null && fields.TryGetValue(key, out result) ? result : null;
    }

    static string Str(object value) { return value as string; }

    static double? Num(object value)
    {
        double result;
        return value != null && double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out result) ? result : (double?)null;
    }

    static DateTimeOffset? Unix(object value, bool milliseconds = false)
    {
        var n = Num(value);
        if (!n.HasValue || !(n.Value > 0 && n.Value < (milliseconds ? 253402300800000d : 253402300800d)))
            return null;
        return milliseconds ? Epoch.AddMilliseconds(Math.Floor(n.Value)) : Epoch.AddSeconds(Math.Floor(n.Value));
    }

    static DateTimeOffset? Iso(object value)
    {
        DateTimeOffset date;
        return DateTimeOffset.TryParse(Str(value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out date) ? date : (DateTimeOffset?)null;
    }

    static IEnumerable Items(object value)
    {
        return value as IList ?? new object[0];
    }

    static string FindExe(string name)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var directories = new List<string>((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
        directories.Add(Path.Combine(local, "agy", "bin"));
        directories.Add(Path.Combine(local, "Programs", "muse"));
        directories.Add(Path.Combine(local, "Programs", "Devin", "resources", "app", "extensions", "windsurf", "devin", "bin"));
        directories.Add(Path.Combine(local, "Programs", "OpenAI", "Codex", "bin"));
        directories.Add(Path.Combine(roaming, "npm"));
        foreach (var entry in directories)
        {
            string directory = entry.Trim().Trim('"');
            if (directory.Length < 3 || !(directory[1] == ':' && (directory[2] == '\\' || directory[2] == '/')))
                continue;
            var exe = Path.Combine(directory, name + ".exe");
            if (File.Exists(exe)) return exe;

            if (name == "muse")
            {
                var marker = Path.Combine(directory, ".muse-version");
                if (!File.Exists(marker)) continue;
                var version = File.ReadAllText(marker).Trim();
                if (!System.Text.RegularExpressions.Regex.IsMatch(version, @"^[a-zA-Z0-9.-]+$")) continue;
                exe = Path.Combine(directory, "muse-bin-" + version + ".exe");
                if (File.Exists(exe)) return exe;
            }
            if (name == "codex" && File.Exists(Path.Combine(directory, "codex.cmd")))
            {
                var npm = Path.Combine(directory, "node_modules", "@openai", "codex");
                foreach (var arch in new[] { "x64", "arm64" })
                {
                    string triple = (arch == "x64" ? "x86_64" : "aarch64") + "-pc-windows-msvc";
                    exe = Path.Combine(npm, "node_modules", "@openai", "codex-win32-" + arch,
                        "vendor", triple, "bin", "codex.exe");
                    if (File.Exists(exe)) return exe;
                    exe = Path.Combine(npm, "vendor", triple, "codex", "codex.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
        }
        return null;
    }

    static async Task<T> Run<T>(string exe, string arguments, Func<Process, Task<T>> read)
    {
        using (var child = new Process())
        {
            child.StartInfo = new ProcessStartInfo(exe, arguments) {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };
            child.Start();
            child.ErrorDataReceived += (sender, e) => { };
            child.BeginErrorReadLine();
            try
            {
                var result = read(child);
                using (var timeout = new System.Threading.CancellationTokenSource())
                {
                    if (await Task.WhenAny(result, Task.Delay(TimeSpan.FromSeconds(25), timeout.Token)) != result)
                        throw new TimeoutException();
                    timeout.Cancel();
                    return await result;
                }
            }
            finally
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(250))
                {
                    try { child.Kill(); } catch (InvalidOperationException) { }
                }
            }
        }
    }

    static Task<string> Command(string exe, string arguments)
    {
        return Run(exe, arguments, child =>
        {
            child.StandardInput.Close();
            return child.StandardOutput.ReadToEndAsync();
        });
    }

    static async Task<object> Reply(Process child, int id)
    {
        string line;
        while ((line = await child.StandardOutput.ReadLineAsync()) != null)
        {
            if (!line.StartsWith("{", StringComparison.Ordinal)) continue;
            var message = Json(line);
            if (Num(Get(message, "id")) == id) return message;
        }
        return null;
    }

    static async Task<Reading> Codex()
    {
        var exe = FindExe("codex");
        if (exe == null) return new Reading { Detail = "Install Codex CLI to see limits." };
        var response = await Run(exe, "--disable plugins app-server", async child =>
        {
            var input = child.StandardInput;
            input.AutoFlush = true;
            await input.WriteLineAsync(@"{""id"":1,""method"":""initialize"",""params"":{""clientInfo"":{""name"":""usage-show"",""version"":""1.0.0""}}}");
            if (Get(await Reply(child, 1), "result") == null) return null;
            await input.WriteLineAsync(@"{""method"":""initialized""}");
            await input.WriteLineAsync(@"{""id"":2,""method"":""account/rateLimits/read""}");
            return await Reply(child, 2);
        });
        return ParseCodex(Get(response, "result"));
    }

    static Reading ParseCodex(object result)
    {
        var reading = new Reading();
        var buckets = Get(result, "rateLimitsByLimitId") as Dictionary<string, object>;
        var general = Get(buckets, "codex") ?? Get(result, "rateLimits");
        reading.Detail = Str(Get(general, "planType"));
        if (!string.IsNullOrEmpty(reading.Detail))
            reading.Detail = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(reading.Detail);
        AddCodexBucket(reading, general, "");
        if (buckets != null)
            foreach (var entry in buckets)
                if (entry.Key != "codex" && Str(Get(general, "limitId")) != entry.Key && entry.Value != general)
                    AddCodexBucket(reading, entry.Value, (Str(Get(entry.Value, "limitName")) ?? entry.Key) + " · ");
        if (reading.Limits.Count == 0) reading.Detail = "No limits reported. Check your Codex CLI sign-in.";
        return reading;
    }

    static void AddCodexBucket(Reading reading, object bucket, string prefix)
    {
        foreach (var key in new[] { "primary", "secondary" })
        {
            var window = Get(bucket, key);
            var minutes = Num(Get(window, "windowDurationMins"));
            var label = minutes == 300 ? "5-hour" : minutes == 10080 ? "Weekly" :
                minutes.HasValue && minutes > 0 ? minutes.Value.ToString("0", CultureInfo.InvariantCulture) + " min" : "Quota";
            reading.Add(prefix + label, 100 - Num(Get(window, "usedPercent")), Unix(Get(window, "resetsAt")));
        }
    }

    static async Task<Reading> Zai()
    {
        string key = Env("Z_AI_API_KEY") ?? Env("ZAI_API_KEY") ?? Env("GLM_API_KEY");
        if (key == null)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var settings = Path.Combine(home, ".claude", "settings.json");
            var candidates = new[] { new[] { Env("ANTHROPIC_BASE_URL"), Env("ANTHROPIC_AUTH_TOKEN") } };
            if (File.Exists(settings))
            {
                try
                {
                    var env = Get(Json(File.ReadAllText(settings)), "env");
                    Array.Resize(ref candidates, 2);
                    candidates[1] = new[] { Str(Get(env, "ANTHROPIC_BASE_URL")), Str(Get(env, "ANTHROPIC_AUTH_TOKEN")) };
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            foreach (var candidate in candidates)
            {
                Uri uri;
                if (Uri.TryCreate(candidate[0], UriKind.Absolute, out uri) && uri.Scheme == "https" &&
                    uri.Host == "api.z.ai" && !string.IsNullOrWhiteSpace(candidate[1]))
                {
                    key = candidate[1];
                    break;
                }
            }
        }
        if (key == null)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var data = Env("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share");
            var auth = Path.Combine(data, "opencode", "auth.json");
            if (File.Exists(auth))
            {
                var credentials = Json(File.ReadAllText(auth));
                key = Str(Get(Get(credentials, "zai-coding-plan"), "key")) ?? Str(Get(Get(credentials, "zai"), "key"));
            }
        }
        if (string.IsNullOrWhiteSpace(key)) return new Reading { Detail = "Set Z_AI_API_KEY to connect your coding plan." };
        using (var request = new HttpRequestMessage(HttpMethod.Get, "https://api.z.ai/api/monitor/usage/quota/limit"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
            using (var response = await Http.SendAsync(request))
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    return new Reading { Detail = "Z.ai rejected the configured key." };
                response.EnsureSuccessStatusCode();
                return ParseZai(Json(await response.Content.ReadAsStringAsync()));
            }
        }
    }

    static string Env(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) value = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    static Reading ParseZai(object result)
    {
        var data = Get(result, "data");
        var reading = new Reading { Detail = "Coding Plan" };
        foreach (var window in Items(Get(data, "limits")))
        {
            var type = Str(Get(window, "type"));
            var unit = Num(Get(window, "unit"));
            var number = Num(Get(window, "number"));
            string label;
            string summaryName = null;
            if (type == "TIME_LIMIT")
            {
                label = unit == 5 && number == 1 ? "Monthly MCP tools" : "MCP tools";
                summaryName = unit == 5 && number == 1 ? "MCP / mo" : "MCP tools";
            }
            else if (type == "TOKENS_LIMIT" || type == "CREDIT_LIMIT")
                label = unit == 3 && number == 5 ? "5-hour" : unit == 6 && number == 1 ? "Weekly" :
                    type == "CREDIT_LIMIT" ? "Credits" : "Tokens";
            else continue;
            reading.Add(label, 100 - Num(Get(window, "percentage")), Unix(Get(window, "nextResetTime"), true), summaryName);
        }
        if (reading.Limits.Count == 0) reading.Detail = "Z.ai returned no coding-plan limits.";
        return reading;
    }

    static async Task<Reading> Muse()
    {
        var exe = FindExe("muse");
        if (exe == null) return new Reading { Detail = "Install Muse Code CLI to see limits." };
        var output = await Command(exe, "usage --json");
        if (!output.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return new Reading { Detail = "Could not read usage. Check Muse CLI 1.4.13+ and sign-in." };
        var response = Json(output);
        var reading = ParseMuse(response);
        return RememberMuse(reading, Str(Get(response, "reason")), MuseAccount());
    }

    static Reading ParseMuse(object result)
    {
        var allowance = Get(result, "allowance");
        var reading = new Reading { Detail = Str(Get(allowance, "tier")) };
        foreach (var key in new[] { "window", "weekly" })
        {
            var window = Get(allowance, key);
            reading.Add(key == "window" ? "5-hour" : "Weekly", 100 - Num(Get(window, "usedPercent")),
                Unix(Get(window, "resetsAtMs"), true));
        }
        if (reading.Limits.Count == 0)
            reading.Detail = Str(Get(result, "reason")) == "server_sent_no_usage"
                ? "No active Muse usage window. Refresh after using Muse."
                : "No limits reported. Check your Muse CLI sign-in.";
        return reading;
    }

    static async Task<Reading> Antigravity()
    {
        var exe = FindExe("agy");
        if (exe == null) return new Reading { Detail = "Install Antigravity CLI to see limits." };
        var output = await Command(exe, "-p /usage --output-format json");
        if (!output.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return new Reading { Detail = "Could not read usage. Check your Antigravity CLI sign-in." };
        return ParseAntigravity(Json(output));
    }

    static Reading ParseAntigravity(object result)
    {
        var reading = new Reading();
        var data = Get(Get(result, "command"), "data");
        foreach (var group in Items(Get(data, "groups")))
        {
            var name = Str(Get(group, "name")) ?? "Models";
            foreach (var bucket in Items(Get(group, "buckets")))
            {
                var window = Str(Get(bucket, "window"));
                var label = window == "5h" ? "5-hour" : window == "weekly" ? "Weekly" :
                    Str(Get(bucket, "name")) ?? "Quota";
                reading.Add(name + " · " + label, 100 * Num(Get(bucket, "remaining_fraction")), Iso(Get(bucket, "reset_time")));
            }
        }
        if (reading.Limits.Count == 0) reading.Detail = "No limits reported. Check your Antigravity CLI sign-in.";
        return reading;
    }

    public static void Check()
    {
        var codex = ParseCodex(Json(@"{""rateLimitsByLimitId"":{""codex"":{""primary"":{""usedPercent"":0,""windowDurationMins"":10080,""resetsAt"":1800000000}},""extra"":{""primary"":{""usedPercent"":100,""windowDurationMins"":300}}}}"));
        var zai = ParseZai(Json(@"{""data"":{""limits"":[{""type"":""CREDIT_LIMIT"",""unit"":3,""number"":5,""percentage"":23,""nextResetTime"":1800000000000},{""type"":""CREDIT_LIMIT"",""unit"":6,""number"":1}]}}"));
        var zaiMcp = ParseZai(Json(@"{""data"":{""limits"":[{""type"":""TIME_LIMIT"",""unit"":5,""number"":1,""percentage"":25}]}}"));
        var muse = ParseMuse(Json(@"{""allowance"":{""window"":{""usedPercent"":9,""resetsAtMs"":1800000000000}}}"));
        var idleMuse = ParseMuse(Json(@"{""reason"":""server_sent_no_usage"",""allowance"":null}"));
        var agy = ParseAntigravity(Json(@"{""command"":{""data"":{""groups"":[{""name"":""Gemini"",""buckets"":[{""window"":""weekly"",""remaining_fraction"":0.75,""reset_time"":""2027-01-15T08:00:00Z""}]}]}}}"));
        if (codex.Limits.Count != 2 || codex.Limits[0].Name != "Weekly" || codex.Limits[0].Remaining != 100 ||
            codex.Limits[1].Remaining != 0 || zai.Limits.Count != 1 || zai.Limits[0].Remaining != 77 ||
            !zai.Limits[0].Reset.HasValue || zai.Limits[0].Reset != codex.Limits[0].Reset ||
            zaiMcp.Limits.Count != 1 || zaiMcp.Limits[0].Name != "Monthly MCP tools" || zaiMcp.Limits[0].Remaining != 75 ||
            muse.Limits.Count != 1 || muse.Limits[0].Remaining != 91 || muse.Limits[0].Reset != zai.Limits[0].Reset ||
            idleMuse.Limits.Count != 0 || !idleMuse.Detail.StartsWith("No active Muse") ||
            agy.Limits.Count != 1 || agy.Limits[0].Name != "Gemini · Weekly" || agy.Limits[0].Remaining != 75 ||
            !agy.Limits[0].Reset.HasValue)
            throw new InvalidOperationException("Quota parser check failed.");
        CheckExtraProviders();
    }
}
