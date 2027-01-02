# Kick Auto Chat

A Windows app that posts messages on a timer from your own Kick account and shows the channel's live chat. It is one file, `KickAutoChat.exe`, with nothing else to install on Windows 10 or 11 (64-bit). If the PC is missing Microsoft's WebView2 component, the app offers its download page.

![Kick Auto Chat window with two bots to switch between, a message list, live chat, channel and timing](docs/screenshot.png)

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

## Live chat

The **Live chat** panel shows new messages from the channel picked under **Send to**, up to the last 200. It starts empty, because it doesn't load older messages. Messages removed by moderators disappear from it too. Chat is not saved.

It reads the same public feed as Kick's website, which isn't part of Kick's official API. If Kick changes it, the panel may stop working, but sending is separate and carries on.

## Copy chat

Tick **Copy the latest message someone else types in chat** to send the newest message from another person each time a message is due. It never copies the same message twice, and it skips your own messages, commands that start with `!`, links, and the KickBot and BotRix bots. Tick **Skip messages that are only emotes** to leave those out too.

When nobody new has typed, it uses your own list. If the list is empty, it waits. Copied messages are sent from your account, so you are responsible for what they say.

## Two bots

Once you are logged in, the switch at the top left changes between your two bots. Each has its own Kick login, channels, messages and timing, and both keep running whichever one you are looking at. A green dot marks a bot that is running.

The second bot reuses the client ID and secret from the first. Its login opens a private Microsoft Edge window, so you can sign in to the other account without signing out of the first. The two bots can't use the same account, and they never copy each other's messages.

**Quit app** closes both.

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

- Two bots at most, with one account and one channel at a time each.
- Before using it in other people's channels, set `AutoLabel` in `desktop/Bot.cs` to `"(auto)"` and rebuild, so their chat can tell the messages are automated. It is empty by default.
- The shortest wait is 5 seconds. It runs until you press Stop, unless you set **Stop after**.
- It slows down when Kick rate limits it, and if Kick refuses a message it skips that one and carries on after at least 60 seconds. It stops if your Kick login no longer works.
