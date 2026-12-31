# DB Schema (SQLite) — M3Undle

## Design Goals
1. Stable channel identity (canonical channel stays stable even if provider changes URL/name/order)
2. Authoritative numbering (tvg-chno owned by us; stable across refresh)
3. Support provider churn + ephemeral channels (PPV/events that appear and disappear)
4. Prepare for future source mapping and reserved schema growth
5. Fast UI: indexed lookups, minimal joins for common screens

## Terminology
- Provider: upstream service (A, B)
- Provider Channel: a channel as seen in a provider playlist at a specific time (volatile)
- Canonical Channel: user-facing channel identity (stable)
- Source: a provider stream candidate for a canonical channel
- Snapshot: materialized output for serving (playlist/xmltv + JSON index)

---

## Tables

### providers
- provider_id (PK, TEXT, uuid)
- name (TEXT, unique)
- enabled (INTEGER, 0/1)
- playlist_url (TEXT) -- required for playlist/file-mode providers; unused for native Xtream providers (see below)
- xmltv_url (TEXT, nullable)
- headers_json (TEXT, nullable)
- user_agent (TEXT, nullable)
- timeout_seconds (INTEGER, default 20)
- max_concurrent_streams (INTEGER, nullable) -- per-provider concurrent stream limit; null = unlimited
- force_mpegts (INTEGER, 0/1, default 0) -- force upstream MPEG-TS stream handling regardless of content-type
- clean_relay_mode (TEXT, default 'auto') -- clean-relay (FFmpeg remux) selection mode for unstable MPEG-TS upstreams
- include_vod (INTEGER, 0/1, default 0) -- include VOD in the lineup; any provider type (Xtream API or M3U playlist)
- include_series (INTEGER, 0/1, default 0) -- include series in the lineup; any provider type (Xtream API or M3U playlist)
- created_utc (TEXT)
- updated_utc (TEXT)

Note: active state lives on `profiles.is_active`.

#### Native Xtream Codes fields
Set when the provider is configured as a native Xtream Codes API provider (as opposed to a playlist/file provider, including one whose M3U URL happens to embed Xtream-style credentials — see `xtream_detected_capable` below).
- xtream_base_url (TEXT, nullable) -- Xtream panel base URL
- xtream_username (TEXT, nullable)
- xtream_encrypted_password (TEXT, nullable) -- AES-256-GCM encrypted; requires `M3UNDLE_ENCRYPTION_KEY` or the rotatable `M3UNDLE_ENCRYPTION_KEYS` (see https://sydney-elvis.github.io/M3Undle/guides/manage-providers/). Never stored in plaintext
- xtream_include_xmltv (INTEGER, 0/1, default 0) -- include the Xtream panel's own XMLTV guide instead of/alongside configured EPG sources
- xtream_detected_capable (INTEGER, 0/1, default 0) -- set true when a `player_api.php` probe succeeds for an M3U-URL-mode provider with embedded credentials; lets a playlist provider be upgraded to native Xtream mode without re-entering credentials
- playlist_expires_utc (TEXT, nullable) -- UTC expiry parsed from the Xtream `player_api.php` `user_info.exp_date`; null if unknown or not Xtream-capable

Indexes:
- idx_providers_enabled(enabled)

---

### profiles
- profile_id (PK, TEXT, uuid)
- name (TEXT, unique)
- enabled (INTEGER, 0/1)
- is_active (INTEGER, 0/1, default 0) -- exactly one profile may have is_active=1; partial unique index enforced
- output_name (TEXT)  -- used for /m3u/<output_name>.m3u and /xmltv/<output_name>.xml
- merge_mode (TEXT)   -- 'single', 'merged', 'redundancy-ready'
- refresh_schedule_kind_override (TEXT, nullable) -- null inherits global; otherwise 'manual'|'1h'|'2h'|'4h'|'6h'|'12h'|'24h'
- refresh_startup_catchup_override (INTEGER, 0/1, nullable) -- null inherits global startup catch-up behavior
- movies_mode, series_mode (TEXT, default 'all') -- 'all'|'picked'|'off'; applied after the provider's own Movies and Series switches
- created_utc (TEXT)
- updated_utc (TEXT)

Indexes:
- idx_profiles_is_active(is_active) UNIQUE WHERE is_active = 1

---

### profile_providers
- profile_id (FK profiles)
- provider_id (FK providers)
- priority (INTEGER) -- lower = preferred
- enabled (INTEGER, 0/1)
PK: (profile_id, provider_id)

Indexes:
- idx_profile_providers_profile(profile_id, priority)

---

### fetch_runs
- fetch_run_id (PK, TEXT, uuid)
- provider_id (FK providers)
- started_utc (TEXT)
- finished_utc (TEXT, nullable)
- status (TEXT) -- 'ok','fail'
- error_summary (TEXT, nullable)
- playlist_etag (TEXT, nullable)
- playlist_last_modified (TEXT, nullable)
- xmltv_etag (TEXT, nullable)
- xmltv_last_modified (TEXT, nullable)
- playlist_bytes (INTEGER, nullable)
- xmltv_bytes (INTEGER, nullable)
- channel_count_seen (INTEGER, nullable)

Indexes:
- idx_fetch_runs_provider_time(provider_id, started_utc DESC)
- idx_fetch_runs_status(status, started_utc DESC)

---

### provider_groups
- provider_group_id (PK, TEXT, uuid)
- provider_id (FK providers)
- raw_name (TEXT)
- normalized_name (TEXT, nullable)
- first_seen_utc (TEXT)
- last_seen_utc (TEXT)
- active (INTEGER, 0/1)

Unique:
- (provider_id, raw_name)

Indexes:
- idx_provider_groups_provider_active(provider_id, active)

---

### catalog_items
Rebuildable, credential-free browse index for VOD titles and distinct series titles. It is not a
saved-selection table and is excluded from portable backups.
- catalog_item_id (PK, TEXT, uuid)
- provider_id (FK providers)
- provider_group_id (FK provider_groups)
- provider_item_key (TEXT) — provider ID when available; otherwise a hash of stable parsed identity
- content_type (TEXT) — `'vod'` | `'series'`
- title (TEXT)
- artwork_url (TEXT, nullable)
- stream_url (TEXT, nullable) — VOD only; the file's direct stream URL, so build-only can rebuild
  the channel without a live fetch. Null for series rows, which aggregate many episodes under one
  row (episode playback is rebuilt from xtream_series_cache or catalog_series_episodes instead)
- episode_count (INTEGER) — discovered episodes represented by a series row; zero for VOD
- first_seen_utc (TEXT)
- last_seen_utc (TEXT)
- active (INTEGER, 0/1)

Unique:
- (provider_group_id, provider_item_key)

Indexes:
- idx_catalog_items_group_item_unique (provider_group_id, provider_item_key)
- idx_catalog_items_group_active_title (provider_group_id, active, title)
- idx_catalog_items_provider_type_active (provider_id, content_type, active)

---

### xtream_series_cache
Persisted get_series_info payload for Xtream-sourced series — the expensive per-series API call
XtreamSeriesExpansionService performs so a series' episode list doesn't need re-fetching on every
refresh. Keyed by the provider's own numeric series ID, not by catalog_items' row ID, so it is
rebuildable independent of catalog_items row churn. Excluded from portable backups.
- provider_id (PK part 1, FK providers)
- series_id (PK part 2, INTEGER) — the Xtream provider's own series ID
- last_modified_epoch (INTEGER) — provider's own change-timestamp for the series; a mismatch
  against the freshly-fetched series list means the cached episodes are stale and need re-expanding
- episodes_json (TEXT) — raw get_series_info response

---

### catalog_series_episodes
Per-episode playback data for a series whose provider gave no stable per-series ID — i.e. a plain
M3U playlist, where each line is already a complete episode rather than something requiring a
separate get_series_info call the way Xtream does (see xtream_series_cache above). Keyed by the
same (provider_group_id, provider_item_key) identity as its parent catalog_items row, so build-only
can rebuild M3U-native series episodes without a live fetch. Excluded from portable backups.
- catalog_series_episode_id (PK, TEXT, uuid)
- provider_id (FK providers)
- provider_group_id (FK provider_groups)
- provider_item_key (TEXT) — matches the parent catalog_items row's key
- episode_key (TEXT) — hash of the episode's stable parsed identity (its stream URL)
- title (TEXT)
- stream_url (TEXT) — the episode's direct stream URL, as parsed from the provider playlist
- first_seen_utc (TEXT)
- last_seen_utc (TEXT)
- active (INTEGER, 0/1)

Unique:
- (provider_group_id, provider_item_key, episode_key)

Indexes:
- idx_catalog_series_episodes_group_item_episode_unique (provider_group_id, provider_item_key, episode_key)
- idx_catalog_series_episodes_provider_active (provider_id, active)

---

### provider_channels
Tracks the volatile world.
- provider_channel_id (PK, TEXT, uuid)
- provider_id (FK providers)
- provider_channel_key (TEXT) -- stable identity: a `v2` hash of tvg-id + stream locator + group. The locator is the provider stream id (`xtream:{id}`) or the stream URL path with host, scheme and credentials removed, so provider URL, password and display-name changes keep the row. Rows written before v2 are matched by their legacy key and keep it, so published stream keys do not change; rows are never purged while referenced by selections, overrides, custom-group membership, channel sources or manual EPG mappings
- display_name (TEXT)
- tvg_id (TEXT, nullable)
- tvg_name (TEXT, nullable)
- logo_url (TEXT, nullable)
- stream_url (TEXT)
- group_title (TEXT, nullable)
- provider_group_id (FK provider_groups, nullable)
- is_event (INTEGER, 0/1)
- is_placeholder (INTEGER, 0/1, default 0) -- blank/empty event slot
- event_slot_key (TEXT, nullable) -- stable identity for the reusable upstream slot
- event_content_key (TEXT, nullable) -- normalized identity for the event content assigned to a slot
- event_title (TEXT, nullable) -- normalized human-readable event title
- event_sport (TEXT, nullable) -- detected sport category (e.g. "football", "mma", "racing")
- event_league (TEXT, nullable) -- detected league or promotion (e.g. "NFL", "UFC", "Formula 1")
- event_participants_json (TEXT, nullable) -- JSON array of participant names (e.g. ["Eagles","Giants"])
- event_start_utc (TEXT, nullable)
- event_end_utc (TEXT, nullable)
- first_seen_utc (TEXT)
- last_seen_utc (TEXT)
- active (INTEGER, 0/1)
- content_type (TEXT, default 'live') -- 'live'|'vod'|'series'
- last_fetch_run_id (FK fetch_runs)

Unique:
- (provider_id, provider_channel_key)  -- when key is available

Indexes:
- idx_provider_channels_provider_active(provider_id, active)
- idx_provider_channels_seen(provider_id, last_seen_utc DESC)
- idx_provider_channels_is_event(provider_id, is_event, event_start_utc)
- idx_provider_channels_placeholder_active(provider_id, is_placeholder, active)
- idx_provider_channels_event_content(provider_id, event_content_key) WHERE event_content_key IS NOT NULL

---

### canonical_channels
Stable identity controlled by you (profile-scoped).
- channel_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- display_name (TEXT)
- channel_number (INTEGER, nullable) -- last published tvg-chno; numbers are assigned by the mapping rules
- origin_provider_channel_id (TEXT, nullable) -- provider channel this was first published from; not an FK, so it outlives the provider
- placement_key (TEXT, nullable) -- `lineup`, or `custom:{custom_group_id}`; a shared group uses its shared_group_id here
- tvg_id (TEXT, nullable)
- group_name (TEXT, nullable)
- logo_url (TEXT, nullable)
- enabled (INTEGER, 0/1)
- is_event (INTEGER, 0/1)
- event_policy (TEXT) -- 'ttl-days','auto-hide-after-end','manual'
- notes (TEXT, nullable)
- created_utc (TEXT)
- updated_utc (TEXT)

Indexes:
- idx_canonical_channels_profile_origin(profile_id, origin_provider_channel_id, placement_key), unique where the origin is set
- idx_canonical_channels_profile_enabled(profile_id, enabled)

---

### channel_sources
Maps canonical channel -> one or more provider sources (future redundancy-ready).
- channel_source_id (PK, TEXT, uuid)
- channel_id (FK canonical_channels)
- provider_id (FK providers)
- provider_channel_id (FK provider_channels)
- priority (INTEGER) -- 1 primary, 2 fallback, etc.
- enabled (INTEGER, 0/1)
- override_stream_url (TEXT, nullable)
- last_success_utc (TEXT, nullable)
- last_failure_utc (TEXT, nullable)
- failure_count_rolling (INTEGER, default 0)
- health_state (TEXT) -- 'unknown','ok','degraded','down'
- created_utc (TEXT)
- updated_utc (TEXT)

Constraints:
- UNIQUE(channel_id, priority)

Indexes:
- idx_channel_sources_channel(channel_id, priority)
- idx_channel_sources_health(health_state, last_failure_utc DESC)

---

### channel_match_rules (optional but recommended)
Auto-suggestion rules for mapping and event classification.
- rule_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- enabled (INTEGER, 0/1)
- match_type (TEXT) -- 'tvg_id','name_contains','regex','group_contains'
- match_value (TEXT)
- target_channel_id (FK canonical_channels, nullable)
- target_group_name (TEXT, nullable)
- default_priority (INTEGER, default 1)
- is_event_rule (INTEGER, 0/1)
- created_utc (TEXT)
- updated_utc (TEXT)

Indexes:
- idx_match_rules_profile(profile_id, enabled)

---

### epg_channel_map
- epg_map_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- channel_id (FK canonical_channels)
- xmltv_channel_id (TEXT)
- source (TEXT) -- 'provider','manual','rule'
- created_utc (TEXT)
- updated_utc (TEXT)

Unique:
- UNIQUE(profile_id, channel_id)
- UNIQUE(profile_id, xmltv_channel_id)

Indexes:
- idx_epg_map_profile(profile_id, xmltv_channel_id)

---

### profile_group_filters
V1 per-group inclusion decisions for a profile. Drives what channels appear in the output.
- profile_group_filter_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- provider_group_id (FK provider_groups)
- decision (TEXT) — `'pending'` | `'include'` | `'exclude'`
- is_new (INTEGER, 0/1) — compatibility flag; in current behavior `pending` groups are treated as new
- channel_mode (TEXT) — `'select'` (manual review) | `'all'` (auto-update)
- tracking_policy (TEXT, default 'review') — event-channel tracking: `'review'` | `'notify'` | `'auto_add_all'` | `'auto_add_populated'` | `'auto_add_matching'`
- tracking_keywords (TEXT, nullable) — comma/newline/pipe-separated free-text keywords for `auto_add_matching`
- output_name (TEXT, nullable) — renames the group in the published output; defaults to provider raw_name
- auto_num_start (INTEGER, nullable) — first channel number for auto-numbering within this group
- auto_num_end (INTEGER, nullable) — last channel number before auto-numbering stops
- track_new_channels (INTEGER, 0/1) — notification preference for pending review noise (notify/mute)
- sort_override (INTEGER, nullable)
- position (INTEGER, nullable) -- place among the profile's groups; never affects channel numbers
- created_utc (TEXT)
- updated_utc (TEXT)

Unique:
- (profile_id, provider_group_id)

Indexes:
- idx_pgf_profile_group_unique (profile_id, provider_group_id)
- idx_pgf_profile_decision (profile_id, decision)
- idx_pgf_profile_tracking_policy (profile_id, tracking_policy)

---

### profile_catalog_group_filters
The movie and series categories a profile has picked. Only used while the profile's `movies_mode` or `series_mode` is
`picked`, and kept otherwise. Picks are what to include, so a category without a row is left out. Rows from early betas
were deleted by the `AddCatalogSelection` migration. Kept separate from live group filters because catalog categories
have no channel-selection, numbering, EPG, or event-tracking behavior.
- profile_catalog_group_filter_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- provider_group_id (FK provider_groups; content_type is `vod` or `series`)
- decision (TEXT) — always `'include'`
- is_new (INTEGER, 0/1) — unused; a category first seen after the newest `updated_utc` is shown as new
- created_utc (TEXT)
- updated_utc (TEXT) — when the profile's picks were last saved

Unique:
- (profile_id, provider_group_id)

Indexes:
- idx_pcgf_profile_group_unique (profile_id, provider_group_id)
- idx_pcgf_profile_decision (profile_id, decision)

---

### profile_event_interest_rules
Structured recurring-interest rules for event channel auto-add/notify/suppress behavior.
- rule_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- provider_id (FK providers, nullable) — optional scope to one provider
- provider_group_id (FK provider_groups, nullable) — optional scope to one group
- enabled (INTEGER, 0/1, default 1)
- match_type (TEXT) — `'keyword'` | `'team'` | `'league'` | `'sport'` | `'fighter'` | `'promotion'` | `'series'`
- match_value (TEXT) — value to match (case-insensitive substring)
- action (TEXT) — `'auto_add'` | `'notify'` | `'suppress'`
- priority (INTEGER, default 100) — evaluation order; lower values are checked first
- created_utc (TEXT)
- updated_utc (TEXT)

Indexes:
- idx_peir_profile_enabled_priority (profile_id, enabled, priority)

---

### profile_group_channel_filters
V1 per-channel selections and overrides within a group filter.
- profile_group_channel_filter_id (PK, TEXT, uuid)
- profile_group_filter_id (FK profile_group_filters)
- provider_channel_id (FK provider_channels)
- state (TEXT) — `'pending'` | `'included'` | `'excluded'`
- display_name_override (TEXT, nullable)
- output_group_name (TEXT, nullable) — moves channel to a different output group
- channel_number (INTEGER, nullable) — explicit `tvg-chno`; takes precedence over auto-numbering
- tvg_id_override (TEXT, nullable) — replaces the provider's `tvg-id` in the snapshot output; lock-gated in UI to prevent accidental EPG breakage
- created_utc (TEXT)
- updated_utc (TEXT)

Unique:
- (profile_group_filter_id, provider_channel_id)

Indexes:
- idx_pgcf_filter_channel_unique (profile_group_filter_id, provider_channel_id)

---

### snapshots
- snapshot_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- created_utc (TEXT)
- status (TEXT) -- 'active','staged','failed','archived'
- playlist_path (TEXT)
- xmltv_path (TEXT)
- channel_index_path (TEXT)
- status_json_path (TEXT)
- channel_count_published (INTEGER)
- error_summary (TEXT, nullable)
- change_class (TEXT, nullable) -- classification of change vs previous snapshot: 'none'|'guide_only'|'lineup'|'breaking'|null (first run)

Indexes:
- idx_snapshots_profile_status(profile_id, status, created_utc DESC)

---

### stream_keys
Stable token used by clients in /stream/<streamKey>.
- stream_key (PK, TEXT)
- profile_id (FK profiles)
- channel_id (FK canonical_channels)
- created_utc (TEXT)
- last_used_utc (TEXT, nullable)
- revoked (INTEGER, 0/1)

Unique:
- UNIQUE(profile_id, channel_id)

Indexes:
- idx_stream_keys_profile(profile_id, revoked)
- idx_stream_keys_channel(channel_id)

---

### xtream_id_assignments
Numeric Xtream IDs that are kept because more than one item wants the same one. The item published first keeps it.
- profile_id (PK, FK profiles)
- kind (PK) -- `stream` or `series`
- numeric_id (PK)
- identity (TEXT)

---

## Observability Additions

The following tables and columns support metrics access, token management, and observability settings.

---

### metrics_tokens
App-generated tokens for Prometheus-compatible metrics scraping.

- metrics_token_id (PK, TEXT, uuid)
- name (TEXT, unique)
- token_hash (TEXT) -- hashed token; plaintext is shown once at creation only
- scope (TEXT, default 'metrics:read')
- created_utc (TEXT)
- last_used_utc (TEXT, nullable)
- expires_utc (TEXT, nullable)

Indexes:
- ux_metrics_tokens_name(name)
- idx_metrics_tokens_expires(expires_utc)

Notes:
- Tokens authenticate only the metrics endpoint.
- Diagnostics APIs continue to use UI/admin authorization.
- Token regeneration is create-new plus delete-old.

---

### site_settings additions (observability)
New columns added to the existing `site_settings` table:

- observability_metrics_enabled (INTEGER, 0/1, default 1)
- observability_metrics_mode (TEXT, default 'LocalOnly') -- 'Disabled'|'LocalOnly'|'Token'|'Public'
- observability_metrics_enable_channel_labels (INTEGER, 0/1, default 0)
- observability_metrics_local_allowed_cidrs (TEXT, nullable) -- newline-separated CIDR list

The configured metrics path remains an app setting (`M3Undle:Observability:Metrics:Path`) because the OpenTelemetry scrape endpoint is mapped at startup.

---

## Alpha 5 Additions

The following tables and columns were added during the Alpha 5 release cycle.

---

### profile_custom_groups
User-defined output groups not tied to a single provider group.
- custom_group_id (PK, TEXT, uuid)
- profile_id (FK profiles)
- name (TEXT) -- user-defined output group name
- decision (TEXT, default 'include') -- 'pending'|'include'|'exclude'
- channel_mode (TEXT, default 'select') -- 'select' (manual review) | 'all' (auto-update)
- tracking_policy (TEXT, default 'review') -- same policy options as profile_group_filters
- tracking_keywords (TEXT, nullable)
- auto_num_start (INTEGER, nullable)
- auto_num_end (INTEGER, nullable)
- track_new_channels (INTEGER, 0/1)
- sort_override (INTEGER, nullable)
- position (INTEGER, nullable) -- place among the profile's groups; never affects channel numbers
- created_utc (TEXT)
- updated_utc (TEXT)

---

### profile_custom_group_channels
Per-channel membership in a custom group.
- custom_group_channel_id (PK, TEXT, uuid)
- custom_group_id (FK profile_custom_groups, CASCADE)
- provider_channel_id (FK provider_channels, CASCADE)
- state (TEXT, default 'included') -- 'pending'|'included'|'excluded'
- channel_number (INTEGER, nullable)
- display_name_override (TEXT, nullable)
- tvg_id_override (TEXT, nullable)
- created_utc (TEXT)
- updated_utc (TEXT)

Unique:
- (custom_group_id, provider_channel_id)

---

### profile_custom_group_provider_links
Linked provider groups that feed channels into a custom group.
- link_id (PK, TEXT, uuid)
- custom_group_id (FK profile_custom_groups, CASCADE)
- provider_group_id (FK provider_groups, CASCADE)
- created_utc (TEXT)

Unique:
- (custom_group_id, provider_group_id)

---

### shared_groups
Groups built once and used by any number of profiles.
- shared_group_id (PK, TEXT, uuid) -- a custom group saved as shared keeps its ID, and so its stream keys
- name (TEXT, NOCASE, unique) -- only shown in M3Undle
- display_name (TEXT) -- what viewers see; not unique
- channel_mode, tracking_policy, tracking_keywords, auto_num_start, auto_num_end -- as profile_custom_groups
- created_utc, updated_utc (TEXT)

### shared_group_channels
- shared_group_channel_id (PK, TEXT, uuid)
- shared_group_id (FK shared_groups, CASCADE)
- provider_channel_id (FK provider_channels, CASCADE) -- moved to the first backup when its provider is deleted
- state (TEXT) -- 'pending'|'included'|'excluded'
- position (INTEGER, nullable) -- null sorts after the placed channels, by number and then name
- channel_number, display_name_override, tvg_id_override (nullable)
- created_utc, updated_utc (TEXT)

Unique:
- (shared_group_id, provider_channel_id)

### shared_group_channel_sources
What a channel plays from, in order, including its own provider channel. No rows means no backups.
- (shared_group_channel_id, provider_channel_id) (PK, both FK, CASCADE)
- priority (INTEGER)

### shared_group_provider_links
- (shared_group_id, provider_group_id) (PK, both FK, CASCADE)
- created_utc (TEXT)

### profile_shared_groups
- (profile_id, shared_group_id) (PK, both FK, CASCADE)
- position (INTEGER) -- place among the profile's groups
- created_utc (TEXT) -- when two shared groups want one number, the one added first keeps it

---

### endpoint_credentials
Playback logins, one per TV or app.
- endpoint_credential_id (PK, TEXT, uuid)
- display_name (TEXT, nullable) -- only shown in M3Undle; the username when null
- username, normalized_username (TEXT, unique)
- password_hash (TEXT)
- enabled (INTEGER, 0/1) -- independent of `site_settings.endpoint_security_enabled`, which decides whether logins are required
- auth_type (TEXT) -- 'password'
- last_used_utc, last_endpoint, last_address, last_user_agent (TEXT, nullable) -- written at most every five minutes; never holds a password
- max_streams (INTEGER, nullable) -- streams at the same time; null follows `site_settings.login_max_streams`, 0 is unlimited
- created_utc, updated_utc (TEXT)

### endpoint_access_bindings
The profile a login opens. One row per login.
- endpoint_access_binding_id (PK, TEXT, uuid)
- endpoint_credential_id (FK endpoint_credentials, CASCADE, unique)
- active_profile_id (FK profiles, nullable) -- null follows the active profile; only logins from before the Logins page have that
- default_profile_id (FK profiles, nullable) -- unused
- virtual_tuner_id (TEXT, nullable) -- the same for every login
- enabled (INTEGER, 0/1) -- always 1
- created_utc, updated_utc (TEXT)

---

### downstream_integrations
Configured downstream client integrations (Jellyfin, Emby, webhook).
- downstream_integration_id (PK, TEXT, uuid)
- profile_id (FK profiles, nullable) -- null = applies to all profiles
- name (TEXT)
- kind (TEXT) -- 'jellyfin'|'emby'|'webhook'
- base_url (TEXT)
- api_key_encrypted (TEXT, nullable) -- AES-256-GCM encrypted; requires M3UNDLE_ENCRYPTION_KEY or the rotatable M3UNDLE_ENCRYPTION_KEYS (see https://sydney-elvis.github.io/M3Undle/guides/manage-providers/)
- webhook_headers_json (TEXT, nullable)
- trigger_on_lineup_update (INTEGER, 0/1, default 1)
- trigger_on_guide_update (INTEGER, 0/1, default 1)
- enabled (INTEGER, 0/1, default 1)
- last_notified_utc (TEXT, nullable)
- last_notify_error (TEXT, nullable)
- created_utc (TEXT)
- updated_utc (TEXT)

---

### site_settings additions (refresh schedule)
New columns added to the existing `site_settings` table:
- refresh_schedule_kind (TEXT, default '6h') -- 'manual'|'1h'|'2h'|'4h'|'6h'|'12h'|'24h'
- refresh_startup_catchup (INTEGER, 0/1, default 1) -- global default for startup catch-up when the active profile has no override

### epg_sources additions
- refresh_interval_hours (INTEGER, nullable) -- per-source cadence override; null = follow global schedule
- last_checked_utc (TEXT, nullable) -- completion of the last **real** upstream check (download, HTTP 304, local file read, or failure). Reusing the on-disk cache because the cadence window has not elapsed never updates it. Not backfilled from `last_success_utc`: historical `last_success_utc` values include cache-only reads (see below), so a source shows Unknown until its next real check
- last_check_status (TEXT, nullable) -- 'ok' | 'not_modified' | 'fail' for the check in `last_checked_utc`

`last_success_utc` keeps its name but now means "last successful real check". Before this change a cadence-skipped cache read was recorded as a synthetic `not_modified` success, which renewed `last_success_utc` (and so the cadence baseline) on every refresh that arrived more often than the source's cadence. The `epg_fetch_runs.status` value `not_modified` now only ever means a genuine HTTP 304.

### system_events additions
- epg_source_id (TEXT, nullable) -- EPG failure/recovery events are keyed by source, so two sources under one provider and standalone sources fail and recover independently. Existing provider-keyed `EpgFetchFailed`/`EpgBackOnline` rows could not be attributed to a source and were retired by the migration; current failures are rebuilt from the next real check. Index `ix_system_events_event_type_epg_source_id` (partial, `epg_source_id IS NOT NULL`)

---

## Notifications

Administrator notifications (Matrix and SMTP email). See [NOTIFICATIONS.md](NOTIFICATIONS.md) for behaviour; this section is the schema. All timestamps are UTC. `revision` columns are application-managed concurrency tokens because SQLite has no row version.

Configuration (user intent; included in settings archives and portable backups):

### notification_settings
Singleton, `id = 1`.
- sending_enabled (INTEGER, 0/1), paused (INTEGER, 0/1), requires_activation (INTEGER, 0/1) -- set by restore/import; sending stays held until the administrator resumes
- activation_epoch (INTEGER) -- bumped on enable, resume, route change and verification so a refreshed current-state occurrence gets its own identity
- failure_delay_minutes, overdue_grace_minutes, reminder_interval_hours, coverage_warn_hours, coverage_warn_percent, coverage_recover_hours, coverage_recover_percent, coverage_gap_minutes, retention_days (INTEGER) -- policy defaults (ranges are validated together)
- identifier_salt (TEXT) -- per-instance secret for hashing failed-sign-in identifiers; never exported
- capacity_suppressed_utc (TEXT, nullable) -- set while the nonterminal-delivery ceiling is rejecting new work
- revision (INTEGER, concurrency token), updated_utc

### notification_destinations
One row per provider kind (`matrix`, `smtp`; unique `kind`).
- destination_id (PK), kind, enabled
- config_revision (INTEGER, concurrency token) -- bumped by any change that affects configuration, targets or verification
- delivery_identity_revision (INTEGER) -- bumped only when the real delivery identity changes (homeserver, room, device, host, port, security, credential, sender address). Recipient edits bump `config_revision` but not this, because recipient identity is the stable recipient ID; re-encrypting the same secret bumps neither
- verified_revision (INTEGER, nullable), verified_utc, verification_status ('Unverified'|'Verified'|'Partial'|'Failed'|'Uncertain'), verification_detail -- a destination is usable only when `verified_revision = config_revision`

### notification_matrix_settings / notification_smtp_settings
One row per destination (PK = FK `destination_id`).
- Matrix: homeserver_url, room_id, access_token_encrypted, bot_user_id, device_id (found when tested), allow_insecure_http (honoured only when the runtime lab gate is also set)
- SMTP: host, port, tls_mode ('starttls'|'tls'), auth_mode ('none'|'password'), username, password_encrypted, sender_address, sender_name
Secrets use the same AES-256-GCM key ring as other credentials and are covered by key status and rotation.

### notification_email_recipients
destination_id, recipient_id (PK), address (case preserved), canonical_key (local part as typed, domain lower-cased; unique per destination), sort_order. One to ten per setup.

### notification_routes
One row per catalog key (`notification_key`, PK). destination_id (nullable FK, null = Off), revision (concurrency token), send_recovery, send_reminders, failure_delay_minutes and reminder_interval_hours (nullable overrides).

Operational state (regenerable; **excluded from portable backups** and discarded on restore, deleted in this order):

### notification_deliveries
delivery_id (PK), occurrence_id (FK, cascade), destination_id (FK, restrict), provider_kind, target_id, target_label, delivery_identity_revision, config_revision, route_revision, state ('Pending'|'Claimed'|'RetryScheduled'|'Accepted'|'Failed'|'Uncertain'|'Suppressed'|'Dismissed'), attempt_count, cycle_number, due_utc, claim_owner, claim_expires_utc, transport_started_utc, accepted_utc, remote_reference, error_code, error_text, suppressed_reason, payload_title, payload_body, payload_link_path, message_id (stable, correlation only), dismissed_utc, revision (concurrency token). Unique: occurrence + destination + target + delivery identity revision. Index on (state, provider_kind, due_utc).

### notification_incident_targets
Whether an opening was accepted for a given target and generation, and whether its recovery was queued/accepted. Survives ordinary history cleanup while a recovery could still be owed. Unique: incident + generation + destination + target + delivery identity revision. FK to `notification_incidents` is restrict.

### notification_occurrences
occurrence_id (PK), occurrence_key (unique producer identity), notification_key, incident_id, generation, kind ('Opening'|'Reminder'|'Recovery'|'OneTime'|'ResolvedSummary'), sequence, policy_revision, activation_epoch, severity, title, body (safe, immutable), subject_label, link_path, occurred_utc, created_utc, materialized_utc (one-time occurrences are closed out once routing has been applied).

### notification_incidents
Condition per subject: notification_key, subject_kind, subject_id, generation, state ('Active'|'Resolved'|'Closed'), severity, first_unhealthy_utc, last_observed_utc, resolved_utc, reason, safe_detail, consecutive_healthy (hysteresis), opened_utc (condition first counted as sustained), last_reminder_utc, reminder_sequence. A partial unique index allows at most one `Active` incident per (notification_key, subject_id); generations survive recurrence.

### notification_condition_observations
Ordered, immutable evidence staged in the **same commit** as the outcome it describes: observation_id (monotonic integer primary key — consumption order is by id, never wall-clock time), evidence_key (`epg.source_check`, `provider.fetch`, `downstream.command`, `security.login`), subject_kind, subject_id, completed_utc, outcome ('ok'|'unchanged'|'failed'), safe_detail (a class of failure, never upstream text), consumed, consumed_utc.

### epg_notification_coverage
Bounded per-channel facts for future-window coverage: epg_source_id (FK, cascade), xmltv_channel_id (unique per source), is_relevant, relevance_context (profile names), intervals_encoded (merged "startUnix-stopUnix;…", at most 400 intervals within about a week), interval_count, evidence_revision, updated_utc. Intervals are written when a source is downloaded; relevance is derived from each profile's committed active publication plus its EPG mappings.

### Retention and capacity
Terminal deliveries, consumed observations and finished incidents older than `retention_days` are deleted in batches. Pending, claimed, failed and uncertain deliveries, active incidents, and acceptance records still needed for a recovery are never deleted by retention. At most 10,000 nonterminal deliveries are held.

---

## Notes / Behavior

### Stable identity despite provider churn
- Canonical channel is what clients effectively bind to (via numbering + stream_key + EPG mapping).
- Provider channels may change name/logo/group/url; canonical identity remains stable.

### Authoritative numbering
- canonical_channels.channel_number is source of truth.
- Sort output by channel_number (tie-break by display_name).

### Snapshot lifecycle
- Build staged snapshot, validate, then atomically mark active.
- Keep last-known-good active if refresh fails.

---

# Appendix A — Event/Ephemeral Channel Detection

## Detection modes
### Mode 1 — Explicit rules (preferred)
Use `channel_match_rules` to identify events by group/name patterns (provider-specific).

### Mode 2 — Heuristics (suggest-only by default)
Signals:
- date/time prefixes in name (e.g., `01/14 07:45 pm | ...`)
- group patterns (e.g., starts with `Live |`)
- keywords (PPV, Live Only, Fixture)
- sudden appearance spikes in volatile groups

Recommendation:
- heuristics mark provider_channels.is_event=1 and create UI suggestions
- do not auto-create canonical channels unless enabled by rule/policy

## Event lifecycle policies (canonical_channels.event_policy)
- ttl-days (recommended default): hide after last_seen_utc + TTL
- auto-hide-after-end: hide after event_end_utc + grace
- manual: admin-controlled

## UI fast path
- “New/Changed from Provider” view (first_seen/last_seen + diffs)
- “Event Channels” view (TTL, bulk hide/archive)

---

# Appendix C — Current Constraints and Reserved Fields

Several schema fields and tables are present for forward-compatibility but are not populated or enforced currently. This appendix documents what is active versus what is reserved for future releases.

## Fields reserved for future use

### `profiles.output_name`
- **Current:** The output name is locked to `m3undle` in Core regardless of this field value. Serving endpoints are always `/m3u/m3undle.m3u` and `/xmltv/m3undle.xml`.
- **Future:** Named output endpoints per profile (e.g. `/m3u/livingroom.m3u`, `/m3u/mancave.m3u`).

### `profiles.merge_mode`
- **Current:** Always `single`. The `merged` and `redundancy-ready` values are schema-valid but unused.
- **Future:** Reserved for possible profile source strategies if user-facing behavior is added later.

### `profile_providers.priority`
- **Current:** Order of the providers within a profile. A new binding goes last and editing a provider keeps its place. The profile's one lineup is numbered one provider at a time in this order. No UI exposes it yet.

## Tables active in V1 (beyond the original design)

### `provider_channels`
- **Current:** Actively populated by each snapshot refresh. Only live channels are persisted; VOD/Series remain in-memory for the snapshot build. Used as the source of truth for the Channels and Channel Mapping pages.
- **Future:** Full population including VOD/Series. Foundation for canonical channel mapping, event detection, and diff-based inbox UX.

### `provider_groups`
- **Current:** Actively populated by each snapshot refresh. Used to drive the group-level inclusion/exclusion UI (Channel Mapping page).
- **Future:** Group catalog extended for group-ordering and dynamic group rules.

### `profile_group_filters` and `profile_group_channel_filters`
- **Current:** Active per-group and per-channel review tables. Store group decision/mode/notify behavior plus per-channel pending/included/excluded state and overrides (name/output group/channel number/`tvg_id_override`).
- **Future:** These tables are the V1 bridge until `canonical_channels` and `channel_sources` are fully activated.

## Tables reserved for future use

### `canonical_channels`
- **Current:** Populated by the snapshot build, one row per published live channel, to hold its stream key in `stream_keys`. The key is derived once, or adopted from the lineup already published, and then reused. Movies and episodes keep derived keys and have no row.
- **Future:** Group inclusion, channel numbering, and DVR stability features.

### `channel_sources`
- **Current:** Holds the ordered sources of a published channel that has at least one backup, primary included. A channel with no rows plays from its origin provider channel. Read at each tune.
- **Future:** Switching source during playback.

### `channel_match_rules`
- **Current:** Schema present, not populated.
- **Future:** Auto-classification rules for mapping provider channels to canonical channels and identifying event/ephemeral channels.

### `epg_channel_map`
- **Current:** Legacy canonical-channel mapping table remains in schema but is not used by the active web EPG pipeline.
- **Future:** Explicit tvg-id mapping between canonical channels and XMLTV channel IDs. Used when provider tvg-ids are unstable or need overriding.

### `epg_sources` / `epg_source_channels` / `epg_channel_mappings` / `epg_fetch_runs`
- **Current:** Active web EPG pipeline stores provider-linked source definitions, discovered source channels, mapping records per profile+provider channel+source, and fetch history. `epg_sources.refresh_interval_hours` (nullable) was added in Alpha 5 to support per-source cadence overrides.
- **Current:** Snapshot refresh compiles a merged guide.xml from enabled sources using source priority, coverage checks, and deduplication.
- **Future:** Align this model with canonical channels for cross-provider EPG identity.

## Notes on stream_keys (V1 pass-through mode)

The `stream_keys` table is defined with `channel_id (FK canonical_channels)` for the future canonical-channel-backed model. In **V1 pass-through mode**, stream keys are not stored in this table at all. Instead, the `channel_index.json` snapshot file serves as the lookup table for `/stream/<streamKey>`.

Stream key derivation in V1:
- Input: `tvg-id` when present; otherwise `displayName + "\u001f" + streamUrl`
- Hash: `SHA-256(stableKey + ":" + profileId)` → base64url → first 16 chars
- Keys are deterministic and stable across refreshes as long as channel identity is stable

---

# Appendix B — Client Compatibility (NextPVR, Jellyfin, Plex)

## What must remain stable
- channel identity (canonical ID + stable stream_key)
- numbering (tvg-chno)
- XMLTV channel ids (epg_channel_map.xmltv_channel_id)
- playlist sort order (by channel_number)

## Playlist conventions
- Header must include url-tvg / x-tvg-url pointing to this service’s XMLTV
- EXTINF should include tvg-chno, tvg-name, tvg-id, group-title, tvg-logo where available
- Stream URLs must be service-owned (/stream/<streamKey>)

## Failure behavior
- If upstream fails, do not churn the lineup.
- Serve last-known-good snapshot and show degraded state in /status + UI.
