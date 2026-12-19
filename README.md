# Usage Show

Usage Show is a lightweight Windows tray app for Codex, Z.ai GLM, Muse Code, Google Antigravity, Cursor, and Devin quotas. It uses the Windows .NET Framework with no additional packages.

## Quick start

Clone the repository and run the build script in PowerShell on x64 Windows.

```powershell
git clone https://github.com/sanketpatel32/usage-show.git
cd usage-show
powershell -NoProfile -ExecutionPolicy Bypass -File ./build.ps1 -Install
```

This installs and launches the app for your Windows user and adds a shortcut to your personal Startup folder. To run it without installation or automatic startup, omit `-Install` and open `build\UsageShow.exe`. Right-click the tray icon and select **Exit** to quit.

## Use the tray

Click the green bars in the system tray or under the taskbar’s **Show hidden icons** arrow. Each provider row labels the allowances it reports. Cursor can show separate monthly model pools or a shared weekly allowance. Devin Max shows its weekly allowance, while plans with a daily allowance show both. Z.ai can report coding and MCP tool quotas with different reset times. Click a provider to see all returned limits and reset times.

The first time you open the flyout, Usage Show fetches your limits. Reopening it before the refresh interval expires shows the previous reading. While the flyout is open, it refreshes automatically at the interval you set. Closing it stops automatic refreshes. Click **Refresh** to request a new reading immediately.

After the first refresh, hover over the tray icon to see the lowest remaining percentage for each provider. The tooltip drops expired limits when you move over the icon. A dash means there is no current reading. Hovering never contacts a provider.

## Automatic setup

| Provider | Configuration the app reuses |
| --- | --- |
| Codex | The local Codex CLI and its active account, including the inherited `CODEX_HOME` if set |
| Z.ai GLM | `Z_AI_API_KEY`, `ZAI_API_KEY`, or `GLM_API_KEY` from Windows environment variables, then Z.ai configuration from Claude Code or OpenCode |
| Muse Code | The signed-in Muse Code CLI (1.4.13 or later) |
| Antigravity | The signed-in Antigravity CLI (`agy`) |
| Cursor | The saved sign-in from Cursor Desktop or the Cursor Agent CLI. If needed, run `cursor-agent login` and refresh. |
| Devin | The saved sign-in from Devin Desktop or the Devin CLI, with `devin` installed. If needed, run `devin auth login` and refresh. |

The app makes usage queries without sending model prompts. Its settings file contains provider choices and the refresh interval. For a missing quota, click the provider to see the status or setup hint.

Muse may withhold allowance data before the first request in a new 5-hour window. Use Muse normally, then refresh Usage Show. While the tray app is running, it can keep the last reported windows for the same sign-in until those windows expire. The provider details show when that reading was reported.

## Customize

Right-click the tray icon and choose **Edit settings**. This opens `%LOCALAPPDATA%\UsageShow\settings.json` in Notepad. For example, to show Z.ai first and Codex second and refresh the open flyout every 10 minutes, use:

```json
{
  "providers": ["zai", "codex"],
  "refreshMinutes": 10
}
```

- Use one or more of `codex`, `zai`, `muse`, `antigravity`, `cursor`, and `devin`. The app queries only the listed providers and shows them in that order. The default includes all six. To show the new providers in an existing list, add `"cursor"` and `"devin"`.
- Set `refreshMinutes` to a whole number from 1 to 60. The default is 3 minutes. Manual refresh works at any interval.
- Save the file, select **Exit** from the tray menu, and reopen the app. Remove the settings file to restore defaults.
- Disable **Usage Show** in Windows Startup apps to turn off automatic startup.

To customize further, fork the repo and edit the tray UI or provider integrations. Run `./build.ps1 -Check` for the parser and settings checks. Add `-Live` to query all providers using your local account setup. [Tray.cs](Tray.cs) · [Quota.cs](Quota.cs) · [ExtraQuotas.cs](ExtraQuotas.cs)

## Uninstall

Choose **Exit** from the tray menu. For an installed copy, open `shell:startup` from the Windows Run dialog and remove the **Usage Show** shortcut. Delete `UsageShow.exe` from `%LOCALAPPDATA%\Programs\UsageShow`. To forget your preferences, also remove `%LOCALAPPDATA%\UsageShow\settings.json`. A portable build has no startup shortcut.

## References

- [Codex App Server rate-limit schema](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/json/v2/GetAccountRateLimitsResponse.json)
- [Z.ai's GLM Coding Plan usage plugin](https://github.com/zai-org/zai-coding-plugins/tree/main/plugins/glm-plan-usage)
- [Meta's Muse Code subscription allowance](https://dev.meta.ai/docs/muse-code/subscriptions)
- [Google Antigravity's quota command](https://antigravity.google/docs/cli/commands/usage/) and [AIQuotaBar's Windows tray integration](https://github.com/MDoots/AIQuotaBar)
- [Cursor, Devin, and Muse quota sources](https://github.com/wakamex/clanker-usage#cursor)
