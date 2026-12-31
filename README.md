# NotiRelay

A Windows tray app that sends Teams messages, Outlook notifications, calendar reminders and battery alerts to a phone through [ntfy](https://ntfy.sh).

**Portfolio project.** You can review this example here. The [license](LICENSE) requires written permission to use the software. The setup instructions below are for authorized deployments.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/main-dark.png">
  <img src="docs/screenshots/main.png" width="760" alt="The Overview page: NotiRelay is relaying to the phone, nothing is waiting, and each source has its own switch.">
</picture>

## What happens after an outage

Imagine a battery alert waiting in the local queue and a sample Teams message arriving while the app is closed. When NotiRelay starts again, it asks whether to send the backlog or discard it and relay new messages only. New messages are sent while the question is open.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/recovery-dark.png">
  <img src="docs/recovery.png" width="420" alt="The unsent notifications dialog offers to send missed messages or start from now.">
</picture>

This is the actual WPF dialog rendered with sample counts. The [preview tool](tools/Preview/Program.cs) loads no inbox or saved queue and sends no notifications. On Windows with .NET 10, reproduce the image with `dotnet run --project tools/Preview -c Release -- recovery.png`, and add `dark` for the dark one.

## What gets forwarded

| Source | Required on the PC | Content sent to ntfy |
| --- | --- | --- |
| Teams | A Power Automate flow writing JSON to a synced OneDrive folder | Sender, plain-text message and attachment names |
| Outlook notifications | Sparse package identity and Windows notification access | Outlook toast content |
| Calendar | Classic Outlook running locally | Meeting subjects, times and locations, including schedule changes, daily agenda and reminders |
| Battery | Windows battery telemetry | Alerts at 30% and 10% while discharging |

**Data boundary.** The app posts to `ntfy.sh` over HTTPS. Anyone who knows a public topic can read its notifications. Use only approved sources and destinations. Windows DPAPI protects saved topics and the delivery queue for the current user. This protection does not extend to the original Teams JSON files or messages delivered to the service.

## Quick start

1. On Windows x64 (Windows 10 build 19041 or newer), run the self-contained executable from [Releases](https://github.com/iulian880/noti-relay/releases). Outlook toasts require the additional registration below.
2. Subscribe to a long, random topic in the ntfy mobile app. Enter the same topic under **Connection** and select **Save**. Each kind of notification can also have a topic of its own.
3. Select **Send test** and confirm that it reaches the phone.
4. Under **Overview**, turn on only the sources you need. NotiRelay remembers each switch and starts those sources again at the next launch.

**Stop sending** holds everything on the PC until you resume. Closing the window keeps NotiRelay in the notification area; **Quit** is in its menu there and under **Settings**, next to **Start with Windows** and the light and dark themes.

### Teams inbox

Configure your own Power Automate flow to write one `.json` file per message directly into the selected folder. NotiRelay deletes message files older than 48 hours from it while Teams is on. The first scan establishes a baseline. To test, add a new file after monitoring starts and use a unique message ID for each subsequent example.

```json
{
  "message": {
    "id": "sample-001",
    "chatId": "demo-chat",
    "from": { "user": { "displayName": "Demo" } },
    "body": { "contentType": "text", "content": "Delivery test" }
  }
}
```

The [parser](src/TeamsMessageParser.cs) also accepts top-level `messageId` and `conversationId` as alternatives to the nested IDs.

### Outlook notification access

On a Windows build machine with the .NET 10 SDK and Windows SDK (`makeappx.exe` and `signtool.exe`), run `.\build-package.ps1`. Copy only `out\deploy` to a permanent folder on the target PC.

Review [the installer](install-current-user.ps1) before running `.\install-current-user.ps1`. It imports a self-signed certificate into the current user's Trusted People store and registers the sparse MSIX. Leave the folder in place while registered. Turn on **Outlook** in the app, which also confirms that its text may be sent to your topic, and grant Windows notification access. Run `.\uninstall-current-user.ps1` before registering a replacement.

## Delivery and diagnostics

The [delivery queue](src/DeliveryQueue.cs) holds up to 500 pending items. The [worker](src/DeliveryWorker.cs) sends each notification as soon as it arrives:

- **No connection:** it tries again after 2 seconds, then at most every 30 seconds, and right away when Windows reports a network change or wakes from sleep.
- **Many waiting:** when 10 or more are due, notifications for the same topic are [joined](src/DeliveryBatch.cs) into one message with the time and sender of each.
- **ntfy.sh limit (HTTP 429):** it waits as long as the server asks, or until the PC is on another network. The free service accepts 250 messages a day from one IP address.
- **After sleep:** Teams messages from the last 30 minutes are sent; the app asks about older ones.

If notifications still arrive late, **Delivery** › **Sent** shows how long each one spent before reaching the PC, on the PC and on the way to ntfy.sh. On Android, turn on **Instant delivery** for the topic in the ntfy app; without it, Android may hold notifications back.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/delivery-dark.png">
  <img src="docs/screenshots/delivery.png" width="760" alt="The Delivery page lists sent notifications with the time each spent before this PC, on this PC and on the way to ntfy.">
</picture>

If a test fails, turn on **Debug log** under **Activity**, try again and check the proxy, DNS, TCP and HTTPS results. Use **Show file** to inspect the log, review it for sensitive information before sharing, then turn it off.

## Development

From the repository root with the .NET 10 SDK installed, run the platform-neutral xUnit tests on Windows, Linux or macOS.

```sh
dotnet test tests/NotiRelay.Tests -c Release
```

Build and launch the desktop app on Windows.

```powershell
dotnet build src -c Release
dotnet run --project src -c Release
```

The [Windows workflow](.github/workflows/build.yml) tests and packages a self-contained `win-x64` executable. Pull requests, pushes to `main` and manual runs produce build artifacts only. To publish a new release, push a fresh tag matching `v<Version>` from [NotiRelay.csproj](src/NotiRelay.csproj). Existing releases are never overwritten by the workflow.
