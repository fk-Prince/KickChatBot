# Kick Auto Chat

A Windows app that posts messages on a timer from your own Kick account. It is one file, `KickAutoChat.exe`, with nothing else to install on Windows 10 or 11 (64-bit). If the PC is missing Microsoft's WebView2 component, the app offers its download page.

![Kick Auto Chat window with a message list, channel, timing and activity log](docs/screenshot.png)

## Setup

1. Turn on 2FA in your Kick account, then open https://kick.com/settings/developer and create an app.
2. Set the app's redirect URL to exactly `http://localhost:3000/callback`.
3. Under **Scopes requested**, tick only these 3:
   - Read user information (including email address)
   - Read channel information
   - Write to chat feed
4. Open `KickAutoChat.exe`, paste in the client ID and secret, and click **Log in with Kick**.
5. Your own channel is ready to use. Add others in the app, only where the streamer agreed.

Login opens your browser and uses port 3000 until it finishes. If another program is using that port, the app tells you.

Minimizing or closing the window keeps the app running next to the clock. Use **Quit app** to shut it down.

## Share it

Send people `KickAutoChat.exe` only. Each person sets up their own Kick app and logs in with their own account. The exe isn't signed, so Windows may show a "Windows protected your PC" warning the first time.

Your keys, login and channels are encrypted in `%LOCALAPPDATA%\KickAutoChat`, not stored in the exe.

## Build

Needs the .NET 10 SDK. Quit the app first, then run:

```
dotnet publish desktop -c Release -o app
```

The result is `app\KickAutoChat.exe`.

## Limits

- One account and one channel at a time.
- Before using it in other people's channels, set `AutoLabel` in `desktop/Bot.cs` to `"(auto)"` and rebuild, so their chat can tell the messages are automated. It is empty by default.
- The shortest wait is 5 seconds. It runs until you press Stop, unless you set **Stop after**.
- It slows down when Kick rate limits it, and if Kick refuses a message it skips that one and carries on after at least 60 seconds. It stops if your Kick login no longer works.
