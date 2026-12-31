# Use a Reverse Proxy

A reverse proxy gives your TVs a short HTTPS address, such as `https://tv.example.com`, instead of a server name and port. This page uses Traefik. It works at home only, or from outside as well.

Send the TV address to the **playback-only port**, not to `8080`. That port has no web UI and always needs a login. See [what it serves](play-away-from-home.md#what-the-playback-only-port-serves).

## 1. Set up M3Undle

```yaml
services:
  m3undle:
    ports:
      - "5004:5004"
      - "8080:8080"
      - "8090:8090"
    environment:
      M3UNDLE_PLAYBACK_PORT: "8090"
      M3UNDLE_PLAYBACK_BASE_URL: "https://tv.example.com"
      M3Undle__ReverseProxy__TrustedProxies: "192.168.1.10"
```

- `M3UNDLE_PLAYBACK_BASE_URL` is the address the **Logins** page shows.
- `TrustedProxies` is the address M3Undle sees Traefik connect from. If Traefik runs in Docker on the same server, trust the Docker network instead: `M3Undle__ReverseProxy__TrustedNetworks: "172.16.0.0/12"`. Use your own range if it differs.
- If Traefik shares a Docker network with M3Undle, `8090` doesn't need to be under `ports:`.

Without the trust setting, playlists contain `http://` addresses and every device seems to have Traefik's address.

## 2. Set up Traefik

Use one of these. Change the entrypoint to your own name, and add your certificate resolver if your other routers name one.

### In a Traefik file

```yaml
http:
  routers:
    m3undle-tv:
      rule: "Host(`tv.example.com`)"
      entryPoints: [websecure]
      service: m3undle-tv
      middlewares: [m3undle-tv-lan]   # home only
      tls: {}

  services:
    m3undle-tv:
      loadBalancer:
        servers:
          - url: "http://192.168.1.20:8090"   # the server M3Undle runs on

  middlewares:
    m3undle-tv-lan:
      ipAllowList:
        sourceRange: ["192.168.0.0/16"]   # your home network
```

### In Docker labels

```yaml
labels:
  - "traefik.enable=true"
  - "traefik.http.routers.m3undle-tv.rule=Host(`tv.example.com`)"
  - "traefik.http.routers.m3undle-tv.entrypoints=websecure"
  - "traefik.http.routers.m3undle-tv.tls=true"
  - "traefik.http.routers.m3undle-tv.service=m3undle-tv"
  - "traefik.http.routers.m3undle-tv.middlewares=m3undle-tv-lan"
  - "traefik.http.middlewares.m3undle-tv-lan.ipallowlist.sourcerange=192.168.0.0/16"
  - "traefik.http.services.m3undle-tv.loadbalancer.server.port=8090"
```

Traefik 2 calls `ipAllowList` `ipWhiteList`.

## 3. Point the name at Traefik

**For home only**, add the name to your own DNS server with Traefik's home address. It needs no public DNS record.

Keep the `m3undle-tv-lan` rule. If Traefik can be reached from the internet, a name that exists only in your own DNS does not protect it: anyone can send that name to your public address. The rule answers them with `403`.

**For outside access as well**, remove the `m3undle-tv-lan` rule and add a public DNS record. Read [Outside access with Cloudflare](#outside-access-with-cloudflare) first if you use it.

## 4. Check it

1. Open the playlist address of a login in a browser. The channel addresses must start with `https://`.
2. Play something, then open the **Logins** page. It should show the device's address, not Traefik's.
3. For home only, open the address from a phone with Wi-Fi off. It must not answer, or answer `403`.

## If a TV can't connect

- **It only accepts HTTP, or refuses the certificate:** use a publicly trusted certificate, not a self-signed one. At home you can also enter `http://<server>:8090`, if that port is published.
- **The app is set up on a website:** the website's servers may have to fetch the playlist themselves. A home-only address can't work for that.
- **It doesn't find the name:** the TV may be using another DNS server than yours.

## Outside access with Cloudflare

**DNS only (grey cloud)** is the simplest for video. Devices connect straight to Traefik, and the settings above are all you need, without the home-only rule. It makes your home's public address visible in DNS, and it doesn't work if your firewall only lets Cloudflare in.

**Proxied (orange cloud)** hides your address, but:

- **Cloudflare's terms restrict video.** Unless you are an Enterprise customer, its [CDN terms](https://www.cloudflare.com/service-specific-terms-application-services/) only allow serving video through its paid services. Cloudflare may limit your account.
- **Don't put Cloudflare Access, a challenge or bot protection on this name.** TV apps can't get past them. M3Undle's own login protects it.
- **M3Undle sees Cloudflare's address instead of the device's**, until both Traefik and M3Undle trust Cloudflare. M3Undle uses that address to tell HLS viewers apart, so stream limits may be counted wrongly.

To show the device's address, use [Cloudflare's current ranges](https://www.cloudflare.com/ips/) in both places, shortened here:

```yaml
# Traefik's own command
- "--entrypoints.websecure.forwardedheaders.trustedips=173.245.48.0/20,103.21.244.0/22,..."
```

```yaml
# M3Undle: the Docker network and the same ranges
M3Undle__ReverseProxy__TrustedNetworks: "172.16.0.0/12,173.245.48.0/20,103.21.244.0/22,..."
M3Undle__ReverseProxy__ForwardLimit: "2"
```

**With Cloudflare Tunnel**, the same points as for a proxied name apply, but trust the Docker network `cloudflared` is on instead of Cloudflare's ranges. Traefik must trust it on the entrypoint the tunnel uses, or playlists contain `http://` addresses.

M3Undle tells Cloudflare not to store anything from this port. Don't add a cache rule that overrides it.

## The web UI

The web UI can have its own name, sent to port `8080`. Don't open that name to the internet without protection in front of it, and turn on [UI Authentication](../concepts/security.md#ui-authentication).
