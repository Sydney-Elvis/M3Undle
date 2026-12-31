# Install with Docker

M3Undle is published to GitHub Container Registry as `ghcr.io/sydney-elvis/m3undle`.

## Quick start

!!! important "Windows: where you put this directory matters"
    On Docker Desktop your containers run inside a Linux VM, and a folder on `C:\` reaches that VM through a translation layer — 9p on the WSL 2 backend, SMB on the older Hyper-V backend. Neither reliably supports the file locking SQLite needs. Bind-mounting `/data` from a Windows path can make M3Undle **hang during startup with nothing in the log**, rather than fail with a clear error.

    Two safe approaches, in order of preference:

    1. **Keep the named volume for `/data`** — this is what the example below does, and it's why the quick start uses `m3undle_data:/data` rather than `./data:/data`. Docker stores the volume inside the VM on a native Linux filesystem, so the translation layer is never involved.
    2. **Put the whole project inside the WSL 2 filesystem** — open a WSL shell and work in `~/m3undle` (reachable from Explorer as `\\wsl$\Ubuntu\home\<you>\m3undle`). Do *not* use `/mnt/c/...`, which is the Windows drive seen through the same translation layer.

    Bind-mounting `./config` from a Windows path is fine either way: it holds small text files that M3Undle only ever reads, with no locking involved.

Create a directory for M3Undle:

```bash
mkdir m3undle && cd m3undle
mkdir config
```

The same two commands work unchanged in PowerShell.

!!! tip "Prefer a hidden config directory?"
    Use `.config` instead of `config` if you'd rather it not show up in a plain `ls`. Just make sure the `volumes:` line in `compose.yaml` matches whichever name you pick — e.g. `./.config:/config`. The directory name is otherwise arbitrary; only the `:/config` container-side path matters.

Create `compose.yaml`:

```yaml
services:
  m3undle:
    image: ghcr.io/sydney-elvis/m3undle:latest
    container_name: m3undle
    ports:
      - "5004:5004"
      - "8080:8080"
    environment:
      TZ: America/New_York
      M3UNDLE_ENCRYPTION_KEY: "replace-with-a-base64-32-byte-key"
    volumes:
      - ./config:/config
      - m3undle_data:/data
    restart: unless-stopped

volumes:
  m3undle_data:
```

Generate an encryption key (needed only if you plan to use Xtream Codes providers — see [Manage Providers](../guides/manage-providers.md)):

```bash
openssl rand -base64 32
```

`openssl` isn't installed on Windows by default. In PowerShell, this produces an equivalent cryptographically-random 32-byte key:

```powershell
$bytes = [byte[]]::new(32)
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
[Convert]::ToBase64String($bytes)
```

Paste the generated value into `M3UNDLE_ENCRYPTION_KEY`, then start M3Undle:

```bash
docker compose up -d
```

## Finish setup in the web UI

!!! important "A running container is not a configured M3Undle installation"
    M3Undle does not include any channels or provider data. After the container starts, open the web UI at `http://<host>:8080`.

The first page asks for a **setup code**, so nobody else can take over your new install. It is in the log:

```bash
docker logs m3undle
```

Enter it and choose your administrator username and password. Then:

1. **[Add a provider](add-first-provider.md)** — use your own playlist or Xtream account, or use the documented IPTV.org example for a credential-free test.
2. **[Map the channels you want](create-first-lineup.md)** — new provider groups begin as unmapped.
3. **Build Output** to publish the lineup.
4. **Create a login for each TV or app** on the **Logins** page. It shows the addresses to enter on the device. Until there is a login, nothing can play. Plex and other HDHomeRun apps that can't send a login have [their own switch](../concepts/security.md#hdhomerun).

Container health only confirms that the application started. Seeing channels and playing a stream confirms that you completed the initial configuration.

## Ports

| Port | Purpose |
|---|---|
| `8080` | Web UI, M3U, XMLTV, Xtream, and general compatibility endpoints |
| `5004` | HDHomeRun-compatible tuning. Serves the web UI too |
| `8090` | Optional. Playlists, guides and streams only, always behind a login. Off until you turn it on |

Don't open `8080` or `5004` to the internet.

To keep the web UI away from your TVs, or to play away from home, turn on the optional port. Add this to `compose.yaml` and run `docker compose up -d`:

```yaml
    ports:
      - "5004:5004"
      - "8080:8080"
      - "8090:8090"
    environment:
      M3UNDLE_PLAYBACK_PORT: "8090"
```

See [Play Away From Home](../guides/play-away-from-home.md), or [Use a Reverse Proxy](../guides/use-a-reverse-proxy.md) for a short HTTPS address.

Keep `5004:5004` published if you plan to use any HDHomeRun-compatible client (NextPVR, Jellyfin Live TV, Emby Live TV, Plex).

## Volumes

| Mount | Required | Purpose |
|---|---|---|
| `/config` | Yes | `config.yaml` and `.env` credential file — files you edit directly |
| `/data` | Yes | SQLite database, snapshots, log files, runtime state, generated browser-playback files |
| `/m3u_data` (or any path) | No | Local `.m3u` files browsable via the in-app file browser — set `M3UNDLE_M3U_DIR` if you use a different container path |

Bind-mounting `./config` keeps configuration files easy to inspect, edit, and back up outside of Docker. The example above uses a Docker-managed volume for `/data`; on Linux, a bind mount (`./data:/data`) works too if you'd rather have that on the host as well. On Windows and macOS, prefer the named volume — see the [Windows note above](#quick-start) and [Named volumes vs. bind mounts](../reference/docker-compose.md#named-volumes-vs-bind-mounts).

`/data` must be writable by whatever user the container runs as — M3Undle creates its database, logs, and snapshots there on startup and crashes immediately if it can't. If you bind-mount `/data` to a host path on Linux instead of using a named volume, **create that directory yourself before the first `docker compose up`**: Docker auto-creates a missing bind-mount source as `root`, which the container often can't write to. See [Container Won't Start](../troubleshooting/container-wont-start.md) if you hit this.

M3Undle reports what it found at startup, so you can confirm the mount is healthy without opening the UI:

```text
Storage: data=/data [ext4 at /data, writable, 407.6 GB free of 491.1 GB]; ...
```

A filesystem of `ext4`, `xfs`, `btrfs`, or `overlay` is fine. `9p`, `cifs`, `smbfs`, or `nfs` means `/data` is reaching a network or translated filesystem, and SQLite may not behave — that's the situation the Windows note above is about.

### Config file integration

Place a `config.yaml` (and optionally a `.env` credential file) directly in the `config/` directory mapped to `/config` — M3Undle finds them automatically, no extra environment variables required:

```
m3undle/
  compose.yaml
  config/            ← or `.config/` if you followed the hidden-directory tip above
    config.yaml    ← provider definitions
    .env           ← credentials (never commit this)
  data/            ← managed by the container
```

If you have a `config.yaml` already, you can import providers from it directly via the Add Provider dialog — see [Add the First Provider](add-first-provider.md).

If M3Undle logs `config.yaml not found` after startup, double-check that the host directory in your `volumes:` line actually matches the one containing `config.yaml` — a common mistake is renaming/moving the config folder without updating the mount, which leaves Docker bind-mounting an empty directory. Run `docker inspect <container> --format '{{json .Mounts}}'` to see exactly what's mounted.

## Tags

| Tag | Tracks |
|---|---|
| `latest` | Latest stable release — moves forward as new stable versions are published |
| `v1.0.0` (or any specific version) | Exact, immutable version — pin to this for full control over updates |

Pre-release builds (`alpha`, `beta`, `rc`) may be published ahead of a future release. They are not recommended for normal use, and a `beta` tag no longer receives updates after v1.0.0 — if you were running `:beta`, switch to `:latest`.

## Updating

```bash
docker compose pull
docker compose up -d
```

Database migrations run automatically on startup.

!!! warning "Coming from v1.1.1 or older"
    The web UI and playback now need a password, and the upgrade turns both on. TVs without a login stop playing. See [what to do](../concepts/security.md#upgrading-from-a-version-without-required-passwords).

## Continue setup

**[Add the First Provider →](add-first-provider.md)**

For advanced Docker options — HDHomeRun auto-discovery, encryption key rotation, and the full environment variable reference — see [Reference > Environment Variables](../reference/environment-variables.md) and [Reference > Docker Compose](../reference/docker-compose.md).
