# Architecture and Project Boundaries

## Project Context

- Runtime: .NET 11 (projects target `net11.0`; ASP.NET Core and EF Core packages 11.0.1), C# 15 (the default for `net11.0`; `LangVersion` is not set)
- UI: Blazor Server with Interactive Server rendering and MudBlazor 9.x (9.8.0 installed)
- Database: SQLite via EF Core 11, with migrations in `src/M3Undle.Web`
- Architecture: single process hosting the Blazor UI, REST API, compatibility endpoints, and background services

## Project Boundaries

Code and test changes should preserve the Core/Web project boundaries. The command-line tool lives in the separate `m3undle-cli` repository and consumes Core as a NuGet package.

### Core

`src/M3Undle.Core` owns product-neutral logic that can be reused by M3Undle Web, the separate `m3undle-cli` repository, and the planned M3U Analyzer.

Behavior belongs in Core when it is deterministic and does not depend on UI, persistence, ASP.NET, terminal rendering, or Web runtime state. Examples include:

- M3U parsing, playlist models, group discovery, group filtering, and group-file merge/validation
- live/VOD/series classification
- provider channel normalization, stream URL normalization, Xtream URL construction, header parsing, and URL redaction
- XMLTV parsing, EPG catalogue records, EPG coverage helpers, EPG channel matching, and event/PPV classification
- reusable environment/URL utilities

Core must not reference:

- `M3Undle.Web`
- ASP.NET Core endpoint/request/response types
- EF Core entities, DbContext, migrations, or persistence services
- Blazor/MudBlazor UI types
- Terminal UI types (for example Spectre.Console)

### Web

`src/M3Undle.Web` owns the web product and must remain stable and secure.

Behavior belongs in Web when it involves:

- Blazor UI and page services
- ASP.NET endpoints, request/response behavior, auth, CORS, OpenAPI, cookies, endpoint credentials, or security filters
- EF Core entities, migrations, DbContext queries, persistence, and database cleanup
- provider secret encryption/decryption and Web configuration services
- snapshot orchestration, refresh scheduling, streaming sessions, HLS generation, proxying, and runtime caching
- mapping Core models to database entities or API contracts

Do not move Web persistence, endpoint, auth, or streaming runtime behavior into Core unless there is an explicit design decision first.

### CLI (separate repository)

The command-line tool moved to the separate `m3undle-cli` repository and is not built from this repo. It consumes `M3Undle.Core` as a NuGet package, so Core's public surface is a compatibility contract (see `docs/spec/core_public_api.md`). Do not add command-line, terminal rendering or CLI-specific behavior here.

### Tests

Tests follow the same boundaries:

- `tests/M3Undle.Core.Tests` tests Core APIs only and must not reference the Web project.
- `tests/M3Undle.Web.Tests` tests Web behavior, integration with persistence/endpoints/security/UI-facing services, and Web adapters around Core.

When moving behavior into Core, move or add the corresponding pure tests to `M3Undle.Core.Tests`, then keep Web tests focused on integration and wiring.

### Dependency Strategy

Web uses a direct `ProjectReference` to Core. External consumers (`m3undle-cli` and the planned M3U Analyzer) use the private GitHub Packages NuGet package (see `docs/spec/nuget_release_guide.md`).

Do not introduce a public NuGet publishing workflow or broader package ecosystem assumptions unless explicitly requested/discussed first.

## Product Invariants

These are load-bearing facts about the running system. Breaking one silently is the kind of change that looks fine in a diff and breaks in-place upgrades, security guarantees, or existing client compatibility.

- EF Core migrations are append-only. `20260605114014_Alpha_Schema` is a frozen baseline (shipped in v1.0.0-beta.1); never edit an already-shipped migration in place — databases that recorded it as applied would silently never receive the change, breaking in-place upgrades and backup restore. Every schema change gets a new migration via `dotnet ef migrations add`. `MigrationBaselineTests` enforces this with a pinned operation count on the baseline.
- Stream relay is a security contract: `/stream/<streamKey>` must relay and must never HTTP 302 redirect to a provider URL, because provider URLs embed credentials.
- Only one profile is active at a time (the default profile used for unqualified/legacy routes) — enforced by a partial unique index on `profiles.is_active = 1`, with `ProfilesPageService`/`ProviderApiEndpoints` clearing other profiles when one is activated. Providers have no such constraint: `Provider.Enabled` can be true for multiple providers at once, and `ProfileProvider` (with a `Priority` column) already supports binding multiple providers to one profile.
- Compatibility endpoints (`/m3u/`, `/xmltv/`, `/stream/`, `/health`, `/status`) are always anonymous.
- Snapshot files live at `{ContentRootPath}/Data/snapshots/m3undle/{snapshotId}/`.
- Output name is locked to `m3undle` in Core. Do not add code paths that change this.
- Snapshot refresh synchronizes discovered groups into `provider_groups` and live channels into `provider_channels`; VOD and series items remain in-memory and are not persisted as provider channels. Preview builds from in-memory `ParsedProviderChannel` data and does not mutate those discovery tables.
- Providers sync separately and each profile is published once from all of its bound, enabled providers, in `profile_providers.priority` order.
- A live channel's stream key is stored the first time it is published (`PublishedChannelIdentity`) and reused after that. Keys are first derived in `SnapshotBuilder.BuildEntry` from the provider channel's stored `provider_channel_key`, its stream URL, group title and display name (when a key exists; otherwise display name, stream URL and group title), joined with unit separators. The input is SHA-256 hashed with `profileId` and truncated to 16 base64url characters. Do not use database-assigned IDs as key inputs, and do not change this derivation: it fixes the channel identities that Jellyfin, NextPVR and HDHomeRun clients track. Channel mapping identity (`provider_channel_key` v2, which excludes host and credentials) is separate from the published stream key; see `docs/design/DB_SCHEMA.md`.
- Refresh and preview (`RefreshPreviewAsync`) builds the preview from in-memory `ParsedProviderChannel` data. It does not upsert channels to the database; only the `fetch_runs` record is written.
- Importing a provider auto-creates a profile with the same name. Use `GetUniqueProfileNameAsync` if the name is taken.
- A profile's movies and series are decided in `CatalogSelection` and nowhere else: the provider's `IncludeVod`/`IncludeSeries` switches first, then the profile's `movies_mode`/`series_mode`, then its picks in `profile_catalog_group_filters`. Picks are only ever what to include, so a new category stays out of a picked profile. A full refresh and a build-only publish must give the same titles with the same stream keys (`CatalogSelectionTests`).
- A playback login names one profile and never falls back to another: a disabled profile stops its logins, and a profile with logins can't be deleted. Only a login without a profile, from before the Logins page, follows the active one. Clients never choose a profile in the address (`LoginTests`).
- `LoginActivity` alone decides whether a login may start another stream. Every client playback route asks it before it opens a provider connection, and HLS routes ask again on every request; the internal relay is not counted. It lives in memory, so a restart starts from zero (`LoginStreamLimitTests`).
- The playback-only port has a pipeline and routes of its own (`PlaybackPortExtensions.UsePlaybackPort`), so a new page or API is not on it. Adding a route to `MapPlaybackEndpoints` or `MapXtreamEndpoints` opens it to the internet; `PlaybackPortTests` lists every allowed route and fails on any other. The internal relay is not on it, so build internal addresses with `PlaybackPort.InternalPort`.
- The HLS proxy fetches only addresses it signed itself (`HlsProxyService.IsIssued`). Never fetch a client-supplied address without that check.
- `CatalogPageService.GetArtworkAsync` is a security contract like the stream proxy: it resolves the artwork URL's host via DNS and rejects loopback/private/link-local/multicast/CGNAT-range addresses (`IsSafeRemoteHostAsync`/`IsBlockedAddress`) before fetching, caps response size at 5 MB, requires an `image/*` content type, and is scoped to catalog items linked to the requesting profile. Any change to this fetch path must preserve that SSRF guard — the endpoint takes a catalog item ID, never an arbitrary URL, specifically so a raw provider/attacker URL can never reach the fetch.
- Administrator notifications never sit on the refresh, publication or streaming path. Producers only stage observations/occurrences in the same commit as their result; sending happens in background workers, and a transport outage must never delay or fail a refresh, a publish or a stream. See [NOTIFICATIONS.md](../design/NOTIFICATIONS.md).
- Notification secrets (SMTP password, Matrix token) are write-only: never returned by an API or page contract, never logged, always encrypted with the key ring, and covered by key rotation. SMTP always requires TLS with normal certificate validation (revocation included), and a Matrix homeserver must use HTTPS except in an isolated lab that sets `M3UNDLE_NOTIFICATIONS_ALLOW_INSECURE_MATRIX_HTTP`.
- A restored or imported instance must not send notifications until its methods are re-tested and sending is explicitly resumed, and operational notification state (deliveries, incidents, observations, coverage facts) is excluded from portable backups.
- Only a real upstream EPG check is health evidence. Reusing the on-disk cache because the cadence window has not elapsed must not update `last_checked_utc`/`last_success_utc`, clear a failure, or publish a recovery.

