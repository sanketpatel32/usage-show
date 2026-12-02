# Usage Show

Usage Show is a lightweight Windows tray app for Codex, Z.ai GLM, Muse Code, and Google Antigravity quotas. It uses the Windows .NET Framework with no additional packages.

## Quick start

Clone the repository and run the build script in PowerShell on x64 Windows.

```powershell
git clone https://github.com/sanketpatel32/usage-show.git
cd usage-show
powershell -NoProfile -ExecutionPolicy Bypass -File ./build.ps1 -Install
```

This installs and launches the app for your Windows user and adds a shortcut to your personal Startup folder. To run it without installation or automatic startup, omit `-Install` and open `build\UsageShow.exe`. Right-click the tray icon and select **Exit** to quit.

## Use the tray

Click the green bars in the system tray or under the taskbar’s **Show hidden icons** arrow. The flyout shows the percentage remaining for 5-hour and weekly windows. Click a provider to see all quota windows and reset times. When several model groups have the same window length, the summary shows the lowest percentage remaining.

Click **Refresh** to fetch current limits. The flyout also refreshes automatically while open. The app stays idle while the flyout is closed. A dash means a window has no reported value.

## Automatic setup

| Provider | Configuration the app reuses |
| --- | --- |
| Codex | The local Codex CLI and its active account, including the inherited `CODEX_HOME` if set |
| Z.ai GLM | `Z_AI_API_KEY`, `ZAI_API_KEY`, or `GLM_API_KEY` from Windows environment variables, then Z.ai configuration from Claude Code or OpenCode |
| Muse Code | The signed-in Muse Code CLI (1.4.13 or later) |
| Antigravity | The signed-in Antigravity CLI (`agy`) |

The app makes usage queries without sending model prompts. Credentials and quota readings stay out of its settings file. For a missing quota, click the provider to see the reported status or setup hint.

## Customize

Right-click the tray icon and choose **Edit settings**. This opens `%LOCALAPPDATA%\UsageShow\settings.json` in Notepad. For example, to show Z.ai first and Codex second and refresh the open flyout every 10 minutes, use:

```json
{
  "providers": ["zai", "codex"],
  "refreshMinutes": 10
}
```

- Use one or more of `codex`, `zai`, `muse`, and `antigravity`. The app queries only the listed providers and shows them in that order. The default includes all four.
- Set `refreshMinutes` to a whole number from 1 to 60. The default is 3 minutes. Manual refresh works at any interval.
- Save the file, select **Exit** from the tray menu, and reopen the app. Remove the settings file to restore defaults.
- Disable **Usage Show** in Windows Startup apps to turn off automatic startup.

To customize further, fork the repo. [Tray.cs](Tray.cs) contains the UI and settings. [Quota.cs](Quota.cs) contains the provider integrations. Build locally with `./build.ps1 -Check` to run the quota parser and settings checks. Add `-Live` to query all four providers using your local account setup.

## References

- [Codex App Server rate-limit schema](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/json/v2/GetAccountRateLimitsResponse.json)
- [Z.ai's GLM Coding Plan usage plugin](https://github.com/zai-org/zai-coding-plugins/tree/main/plugins/glm-plan-usage)
- [Meta's Muse Code subscription allowance](https://dev.meta.ai/docs/muse-code/subscriptions)
- [Google Antigravity's quota command](https://antigravity.google/docs/cli/commands/usage/) and [AIQuotaBar's Windows tray integration](https://github.com/MDoots/AIQuotaBar)
