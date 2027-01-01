# Kick Auto Chat

Posts messages on a timer from your own Kick account. You need Node 22.6 or newer. Running it needs no packages; `npm install` only adds types for your editor.

## Setup

1. Turn on 2FA in your Kick account, then open https://kick.com/settings/developer and create an app.
2. Set the app's redirect URL to exactly `http://localhost:3000/callback`.
3. Allow these permissions: `user:read`, `channel:read`, `chat:write`.
4. Copy `env.example` to `.env` and paste in the client ID and secret.
5. Your own channel is ready to use. Add others on the page, only where the streamer agreed.
6. Run `npm start`, open http://localhost:3000 and click **Log in with Kick**.

## Desktop app

Open **Kick Auto Chat** from the desktop shortcut. It starts the server hidden and shows the page in its own window. Minimizing or closing the window keeps it running next to the clock. Your messages and settings are saved. Use **Quit app** to shut everything down.

To rebuild it after changing `desktop/` (needs the .NET 10 SDK), quit the app and run:

```
dotnet publish desktop -c Release -o app
```

Changes to `server.ts` need no rebuild. Quit the app and open it again.

## Limits

- One account and one channel at a time.
- Before using it in other people's channels, set `AUTO_LABEL` in `server.ts` to `"(auto)"`, so their chat can tell the messages are automated. It is empty by default.
- In other people's channels, waits under 30 seconds stop after 20 messages.
- The shortest wait is 5 seconds. It runs until you press Stop, unless you set **Stop after**.
- It slows down when Kick rate limits it, and stops if Kick refuses a message.

Keep `.env` and `tokens.json` private. `tokens.json` is your Kick login.
