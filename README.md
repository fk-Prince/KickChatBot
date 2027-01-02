# Kick Auto Chat

A Windows app that posts messages on a timer from your own Kick account and shows the channel's stream and live chat. It is one file, `KickAutoChat.exe`, with nothing else to install on Windows 10 or 11 (64-bit). If the PC is missing Microsoft's WebView2 component, the app offers its download page.

![Kick Auto Chat window with two bots to switch between, a message list, the stream with a volume slider, live chat, channel and timing](docs/screenshot.png)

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

## Stream

The **Stream** panel plays the channel picked under **Send to**, using Kick's own embedded player. The volume starts at 0. Drag the slider or type a percentage, and **Mute** and **Unmute** switch the sound off and back to where it was. **Hide stream** turns the stream off. The app remembers both.

Each bot has its own stream. Both keep playing when you switch between the bots, and you hear only the one you are looking at. If both bots are on the same channel, it plays once. Two streams use about twice the internet data, so hide the one you don't need.

Streams stop while the app is minimized or closed to the clock area, and start again when you open the window. Sending carries on either way.

## Run with the stream

Under **Timing**, tick **Run only while the stream is live** and the bot starts on its own when the channel under **Send to** goes live, then stops when the stream ends. It checks every 30 seconds, so Start and Stop can lag a little.

- The app has to be open or minimized. The setting is remembered, and each bot has its own.
- If you press **Stop**, or **Stop after** is reached, it stays stopped until the next stream.
- Picking another channel under **Send to** makes it wait for that channel instead. If the bot is already running, it finishes the current stream first.
- Changes to your messages and timing are used the next time it starts. Click **Apply changes** to use them right away.

## Live chat

The **Live chat** panel shows new messages from the channel picked under **Send to**, up to the last 200. It starts empty, because it doesn't load older messages. Messages removed by moderators disappear from it too. Chat is not saved.

It reads the same public feed as Kick's website, which isn't part of Kick's official API. If Kick changes it, the panel may stop working, but sending is separate and carries on.

## Replies to you

Under **Activity**, click **Replies to me** to see only the chat messages that reply to your account or mention it with @. The number counts new ones. It keeps the last 100 until you close the app or log out.

It covers the channel the bot is running in and the one under **Send to**, and each bot has its own list. Kick's private whispers aren't included, because the app can only read public chat.

## Copy chat

Tick **Copy the latest message someone else types in chat** to send the newest message from another person each time a message is due. It never copies the same message twice, and it skips your own messages, commands that start with `!`, links, and the KickBot and BotRix bots. Tick **Skip messages that are only emotes** to leave those out too. **Skip messages with subscriber emotes from any channel** is on by default, because Kick refuses emotes your account hasn't unlocked. Only Kick's free emotes are copied while it is on.

When nobody new has typed, it uses your own list. If the list is empty, it waits. Copied messages are sent from your account, so you are responsible for what they say.

## Two bots

Once you are logged in, the switch at the top left changes between your two bots. Each has its own Kick login, channels, messages and timing, and both keep running whichever one you are looking at. A green dot marks a bot that is running.

The second bot reuses the client ID and secret from the first. Its login opens a private Microsoft Edge window, so you can sign in to the other account without signing out of the first. The two bots can't use the same account, and they never copy each other's messages.

**Quit app** closes both.

## Share it

Send people `KickAutoChat.exe` only. Each person sets up their own Kick app and logs in with their own account. The exe isn't signed, so Windows may show a "Windows protected your PC" warning the first time.

Your keys, login, channels and the settings for running with the stream are encrypted in `%LOCALAPPDATA%\KickAutoChat`, not stored in the exe.

## Build

Needs the .NET 10 SDK. Quit the app first, then run:

```
dotnet publish desktop -c Release -o app
```

The result is `app\KickAutoChat.exe`.

## Limits

- Two bots at most, with one account and one channel at a time each.
- Before using it in other people's channels, set `AutoLabel` in `desktop/Bot.cs` to `"(auto)"` and rebuild, so their chat can tell the messages are automated. It is empty by default.
- The shortest wait is 5 seconds. It runs until you press Stop, unless you set **Stop after** or run it with the stream.
- If the channel has slow mode on, it waits at least that long plus 2 seconds between messages, even if your own wait is shorter.
- It slows down when Kick rate limits it, and if Kick refuses a message it skips that one, shows it under **Activity**, and carries on after at least 60 seconds. It stops if your Kick login no longer works.
