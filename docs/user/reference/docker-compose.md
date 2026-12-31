# Docker Compose

Reference for compose-level options beyond the [Install with Docker](../getting-started/install-with-docker.md) quick start.

## Named volumes vs. bind mounts

The quick start bind-mounts `./config` so configuration files are easy to inspect, edit, and back up directly on the host. If you'd rather use Docker-managed storage for both, named volumes work too:

```yaml
services:
  m3undle:
    image: ghcr.io/sydney-elvis/m3undle:latest
    volumes:
      - m3undle_config:/config
      - m3undle_data:/data
    # ...rest of the service definition

volumes:
  m3undle_config:
  m3undle_data:
```

Named volumes avoid the ownership requirement on Linux and can give better I/O performance, but you can't browse the files directly from the host.

!!! important "On Windows and macOS, use a named volume for `/data`"
    Docker Desktop runs containers in a Linux VM, and bind mounts from the host reach it through a translation layer — 9p or SMB on Windows, VirtioFS or gRPC-FUSE on macOS. These do not reliably provide the POSIX file locking SQLite depends on. A named volume lives inside the VM on a native Linux filesystem and sidesteps the problem entirely.

    Symptoms of getting this wrong range from `database is locked` errors to M3Undle **hanging during startup with nothing in the log** — the container shows `Up … (unhealthy)` and never begins listening. See [Container runs but never becomes healthy](../troubleshooting/container-wont-start.md#container-runs-but-never-becomes-healthy).

    `/config` is safe to bind-mount on any platform: M3Undle only reads those files, and no locking is involved.

The bind-mount host directory name is arbitrary — `./config`, `./.config` (hidden), or anything else works, as long as the `volumes:` entry's host-side path matches wherever `config.yaml` actually lives. Renaming or moving that directory without updating the corresponding `volumes:` line is a common cause of `config.yaml not found` errors after otherwise-successful startups.

If you bind-mount instead on Linux, create the host directory yourself (`mkdir -p ./data`) before the first `docker compose up`. Docker auto-creates a missing bind-mount source as `root`, and M3Undle needs write access to `/data` from the moment it starts — a root-owned directory it can't write to causes an immediate crash. See [Container Won't Start](../troubleshooting/container-wont-start.md).

This ownership step doesn't apply on Docker Desktop, which maps host files to the container user for you. That convenience is also why the locking problem above is easy to miss there: permissions look fine, and the failure shows up as a hang rather than a permission error.

## Generated HLS storage sizing

See [Browser Playback](../guides/browser-playback.md) for how to size the `/data/hls-work` scratch space used by generated HLS sessions.

## Tags

| Tag | Tracks | Notes |
|---|---|---|
| `latest` | Latest **stable** release | Moves forward as new stable versions are published |
| `v1.0.0` (or any specific version) | Exact, immutable version | Pin to this for full control over updates |

Pre-release builds (`alpha`, `beta`, `rc`) may be published ahead of a future release and are not recommended for normal use. The `beta` tag no longer receives updates after v1.0.0 — if you were running `:beta`, switch to `:latest`.

## Updating

```bash
docker compose pull
docker compose up -d
```

Database migrations run automatically on startup.

## Changing ports

Change the host-side port without touching the container:

```yaml
ports:
  - "9090:8080"  # host:container
```

To change the port the container listens on internally:

```yaml
environment:
  ASPNETCORE_URLS: "http://+:5004;http://+:9090"
ports:
  - "9090:9090"
healthcheck:
  test: ["CMD", "curl", "--fail", "--silent", "http://127.0.0.1:9090/livez"]
```

The image's own health check uses `8080`, so it has to change too.

To open a port for playback only, without the web UI, see [Play Away From Home](../guides/play-away-from-home.md). To put it behind Traefik, see [Use a Reverse Proxy](../guides/use-a-reverse-proxy.md).

See [Environment Variables](environment-variables.md) for the full `ASPNETCORE_URLS` behavior and [HDHomeRun-Compatible Clients](../clients/hdhomerun-compatible-clients.md) if you're changing the HDHomeRun port specifically.
