# Security

M3Undle is locked from the first start. There are two separate locks, and only an administrator can turn them off.

| | Protects | Who signs in |
|---|---|---|
| **Web UI sign-in** | The web UI and its API | You, the administrator |
| **Playback logins** | Playlists, the guide, streams, Xtream and HDHomeRun | Each TV or app, with a login from the **Logins** page |

## The first start

1. Find the setup code in M3Undle's log:

    ```bash
    docker logs m3undle
    ```

2. Open the web UI. Enter the code and choose a username and password. The code changes at every restart, until there is an administrator.
3. On the **Logins** page, create a login for each TV or app. Until there is one, nothing can play.

To skip the setup code, set [`M3UNDLE_ADMIN_USER` and `M3UNDLE_ADMIN_PASSWORD`](../reference/environment-variables.md#optional-authentication) before the first start.

## Upgrading from a version without required passwords

The upgrade turns **both** locks on, whatever they were set to. Every TV or app without a login stops playing until you give it one.

1. If you never had a web UI sign-in, do the first two steps above.
2. Open **Logins**. A username and password you already used for playback is there and still works.
3. Create the logins you need. Enter the addresses the page shows on each device.
4. For Plex, or anything else that uses HDHomeRun, see [HDHomeRun](#hdhomerun) below.

`M3UNDLE_AUTH_ENABLED=false` no longer opens the web UI.

## Web UI sign-in

To run without it, open **Settings → Security** and select **Run without a sign-in**. Anyone who can reach M3Undle can then change everything. Every page shows a warning until you turn it back on.

Set `M3UNDLE_AUTH_ENABLED=true` to make sure it can't be turned off there.

If you forgot your password, see [Environment Variables](../reference/environment-variables.md#optional-authentication).

## Playback logins

Each login opens one profile. It can be disabled on its own and can have a stream limit. Passwords are stored as a hash.

To play without logins, turn off **Require a login for playback** under **Settings → Security**. Every device then gets the active profile, whatever it signs in with. The [playback-only port](../guides/play-away-from-home.md) always needs a login.

Under **Advanced options** you can also turn off the Xtream protocol. All its addresses then answer `404`.

## HDHomeRun

HDHomeRun needs a playback login too, but many of its apps can't send one. Plex is an example. For those, open **Settings → HDHomeRun**:

1. Turn off **Require a login for HDHomeRun**.
2. Check **Allowed Networks**. M3Undle fills in the private network ranges. Use only your own, such as `192.168.1.0/24`, or a single device, such as `192.168.1.20/32`.
3. Save.

Every device on those networks can then watch the active profile without a password, including a TV that has a login for another profile. Everything else keeps its password.

!!! warning "Docker can hide where a visitor comes from"
    With some Docker setups, every visitor seems to come from a private address, also one from the internet. So don't rely on Allowed Networks to keep the internet out: never forward `5004` or `8080`.

Allowed Networks also works together with a login. It covers discovery, the lineup and tuning.

## Notification credentials

The SMTP password and Matrix access token used by [Administrator Notifications](../guides/notifications.md) are encrypted with your encryption key, never shown again after saving, and covered by key rotation. Without an encryption key they are refused rather than stored in the clear. SMTP always uses TLS with certificate validation, and a Matrix homeserver must use HTTPS. Sign-in alerts contain only a count and a short account reference — never the name typed, the client address or the browser. The `/api/v1/notifications` API needs the web UI sign-in.

## Check it

Open the playlist address without a username and password, for example `http://<host>:8080/m3u/m3undle.m3u`. The answer must be `401`.

How passwords are stored and checked is described in [Profile and Security Model](../architecture/profile-and-security-model.md).
