# Play Away From Home

The normal ports, `8080` and `5004`, both serve the web UI. **Never open either of them to the internet.** M3Undle can open an extra port that serves only playlists, guides and streams.

## What the playback-only port serves

| Works | Not there (`404`) |
|---|---|
| M3U playlist and XMLTV guide | Web UI and its sign-in page |
| Xtream apps | API, metrics and health checks |
| Live channels, movies and series | HDHomeRun |

- **A login is always required**, even if logins are not required on the other ports. The login decides which profile the device gets, so one port is enough for every TV.
- HDHomeRun is left out because most of its clients can't sign in.

## Turn it on

1. Set the port and publish it in `compose.yaml`:

    ```yaml
    ports:
      - "5004:5004"
      - "8080:8080"
      - "8090:8090"
    environment:
      M3UNDLE_PLAYBACK_PORT: "8090"
    ```

2. Run `docker compose up -d`.
3. In the web UI, open **Logins** and create a login for each device.
4. Make **only this port** reachable from outside, in one of two ways:
    - **Through a reverse proxy or tunnel**, which also gives you HTTPS. See [Use a Reverse Proxy](use-a-reverse-proxy.md).
    - **Forward the port** on your router. Logins are then sent unencrypted.
5. From a phone with Wi-Fi off, open the public address in a browser. It must show nothing (`404`).

To use another port number, change it in all three places in `compose.yaml`. It can't be one the web UI uses.

## Show the right address on the Logins page

The Logins page shows the address to enter on each device. By default this is the address in your browser with the playback port. If devices use a public name, HTTPS or another port number, set it:

```yaml
M3UNDLE_PLAYBACK_BASE_URL: "https://tv.example.com"
```

This only changes what the page shows. Playlists always contain the address the device itself used.

## Use HTTPS if you can

Playback addresses contain the username and password, and plain HTTP sends them unencrypted. If your apps support HTTPS, put a reverse proxy with a certificate in front of this port. See [Use a Reverse Proxy](use-a-reverse-proxy.md).

## Good habits

- Let M3Undle generate the password.
- Give every device its own login, so you can disable one without affecting the others. This also goes for a website that sets up a TV app, because it may store the login.
- Set a stream limit on each login. Every viewer away from home uses your upload bandwidth and one of your provider's streams.
- Turn on [UI Authentication](../concepts/security.md#ui-authentication) as well. It protects the web UI from other devices on your network.
