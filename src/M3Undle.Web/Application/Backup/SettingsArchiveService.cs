using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using M3Undle.Core;
using M3Undle.Web.Application;
using M3Undle.Web.Application.Notifications;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace M3Undle.Web.Application.Backup;

/// <summary>
/// Exports and imports the small, logical settings graph used to seed a clean instance. Full
/// portable backups remain owned by <see cref="PortableBackupService"/> and are intentionally
/// not routed through this service.
/// </summary>
public sealed class SettingsArchiveService(
    ApplicationDbContext db,
    RuntimePaths runtimePaths,
    SecretEncryptionService encryption,
    AppBuildInfo buildInfo,
    ILogger<SettingsArchiveService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;
    private const int ArgonMemoryKiB = 65_536;
    private const int ArgonIterations = 3;
    private const int ArgonParallelism = 1;

    public async Task<SettingsArchiveResult> CreateAsync(string passphrase, CancellationToken cancellationToken)
    {
        try
        {
            var document = await CreateDocumentAsync(cancellationToken);
            var backupId = Guid.NewGuid().ToString("N");
            var createdUtc = DateTime.UtcNow;
            var hasEncryptedValues = document.Providers.Any(x => x.XtreamEncryptedPassword is not null)
                || document.DownstreamIntegrations.Any(x => x.ApiKeyEncrypted is not null)
                || (document.Notifications?.Destinations.Any(x => x.AccessTokenEncrypted is not null || x.PasswordEncrypted is not null) ?? false);

            var appliedMigrations = await db.Database.GetAppliedMigrationsAsync(cancellationToken);
            var manifest = new SettingsArchiveManifest
            {
                FormatIdentifier = SettingsArchiveFormat.Identifier,
                FormatVersion = SettingsArchiveFormat.CurrentVersion,
                DocumentVersion = SettingsArchiveFormat.CurrentDocumentVersion,
                Scope = "settings",
                AppVersion = buildInfo.Version,
                SchemaVersion = appliedMigrations.LastOrDefault(),
                BackupId = backupId,
                CreatedUtc = createdUtc,
                EncryptionKeyId = hasEncryptedValues ? encryption.ActiveKeyId : null,
                EncryptionKeyFingerprint = hasEncryptedValues ? encryption.ActiveKeyFingerprint : null,
                SettingsEntities = ["SiteSettings", "Providers", "Profiles", "ProfileProviders", "DownstreamIntegrations", "Notifications"],
            };
            var archiveBytes = EncryptPayload(new SettingsArchivePayload { Manifest = manifest, Document = document }, passphrase);

            var backupsDir = Path.Combine(runtimePaths.DataDirectory, "backups");
            Directory.CreateDirectory(backupsDir);
            var workDir = Path.Combine(backupsDir, $".settings-work-{backupId}");
            Directory.CreateDirectory(workDir);
            try
            {
                var fileName = $"m3undle-settings-{createdUtc:yyyyMMdd-HHmmss}-{backupId[..8]}{PortableBackupFormat.ArchiveExtension}";
                var temporaryPath = Path.Combine(workDir, fileName);
                var finalPath = Path.Combine(backupsDir, fileName);

                await File.WriteAllBytesAsync(temporaryPath, archiveBytes, cancellationToken);

                SetOwnerOnlyPermissions(temporaryPath);
                File.Move(temporaryPath, finalPath, overwrite: false);
                logger.LogInformation("Settings archive {BackupId} created at {Path}.", backupId, finalPath);
                return SettingsArchiveResult.Succeeded(finalPath, manifest);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(archiveBytes);
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Settings archive creation failed.");
            return SettingsArchiveResult.Failed(ex.Message);
        }
    }

    public async Task<SettingsArchivePreflightResult> PreflightAsync(string archivePath, string? passphrase, CancellationToken cancellationToken)
    {
        if (!File.Exists(archivePath))
            return SettingsArchivePreflightResult.NotSettingsArchive();
        if (new FileInfo(archivePath).Length > PortableBackupFormat.MaxMetadataEntrySizeBytes)
            return SettingsArchivePreflightResult.Failed(["Settings archive exceeds the configured size limit."]);

        try
        {
            var archiveBytes = await File.ReadAllBytesAsync(archivePath, cancellationToken);
            try
            {
                EncryptedSettingsArchive? archive;
                try
                {
                    archive = JsonSerializer.Deserialize<EncryptedSettingsArchive>(archiveBytes, JsonOptions);
                }
                catch (JsonException)
                {
                    return SettingsArchivePreflightResult.NotSettingsArchive();
                }

                if (archive?.Header is null || !string.Equals(archive.Header.FormatIdentifier, SettingsArchiveFormat.Identifier, StringComparison.Ordinal))
                    return SettingsArchivePreflightResult.NotSettingsArchive();
                if (!ValidateHeader(archive.Header))
                    return SettingsArchivePreflightResult.Failed(["Settings archive has an unsupported encryption header."]);
                if (string.IsNullOrWhiteSpace(passphrase))
                    return SettingsArchivePreflightResult.Failed(["A passphrase is required to read a settings archive."]);

                SettingsArchivePayload payload;
                try
                {
                    payload = DecryptPayload(archive, passphrase);
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
                {
                    return SettingsArchivePreflightResult.Failed(["Unable to decrypt settings archive."]);
                }

                if (payload.Manifest is null || payload.Document is null)
                    return SettingsArchivePreflightResult.Failed(["Settings archive does not contain a valid settings payload."]);

                var manifest = payload.Manifest;
                var document = payload.Document;
                var errors = new List<string>();
                if (!string.Equals(manifest.FormatIdentifier, SettingsArchiveFormat.Identifier, StringComparison.Ordinal)
                    || manifest.FormatVersion != SettingsArchiveFormat.CurrentVersion
                    || !string.Equals(manifest.Scope, "settings", StringComparison.Ordinal))
                {
                    errors.Add("Settings archive payload has an unsupported format.");
                }
                if (!SettingsArchiveFormat.IsSupportedDocumentVersion(manifest.DocumentVersion))
                    errors.Add($"Unsupported settings document version '{manifest.DocumentVersion}'.");
                try
                {
                    errors.AddRange(ValidateDocument(document));
                }
                catch (Exception) when (document.Providers is null
                    || document.Profiles is null
                    || document.ProfileProviders is null
                    || document.DownstreamIntegrations is null)
                {
                    errors.Add("Settings archive contains an invalid null entity section.");
                }

                if (manifest.EncryptionKeyId is not null)
                {
                    var fingerprint = encryption.GetKeyFingerprint(manifest.EncryptionKeyId);
                    if (fingerprint is null)
                        errors.Add($"Required encryption key '{manifest.EncryptionKeyId}' is not present in the current key ring.");
                    else if (!string.Equals(fingerprint, manifest.EncryptionKeyFingerprint, StringComparison.Ordinal))
                        errors.Add($"Encryption key '{manifest.EncryptionKeyId}' is present but its key material does not match this settings archive.");
                }

                if (errors.Count == 0)
                    errors.AddRange(ValidateEncryptedValues(document, manifest));

                return errors.Count == 0
                    ? SettingsArchivePreflightResult.Succeeded(manifest, document)
                    : SettingsArchivePreflightResult.Failed(errors, manifest);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(archiveBytes);
            }
        }
        catch (IOException ex)
        {
            return SettingsArchivePreflightResult.Failed([ex.Message]);
        }
    }

    public async Task<SettingsImportResult> ApplyAsync(string archivePath, string passphrase, CancellationToken cancellationToken)
    {
        var preflight = await PreflightAsync(archivePath, passphrase, cancellationToken);
        if (!preflight.IsSettingsArchive)
            return SettingsImportResult.Failed("Settings-mode import accepts only settings-scoped archives; importing settings from a full archive is not yet supported.");
        if (!preflight.Success)
            return new SettingsImportResult(false, preflight.Errors, new Dictionary<string, int>());

        var document = preflight.Document!;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (await db.Providers.AnyAsync(cancellationToken)
                || await db.Profiles.AnyAsync(cancellationToken)
                || await db.ProfileProviders.AnyAsync(cancellationToken)
                || await db.DownstreamIntegrations.AnyAsync(cancellationToken))
            {
                return SettingsImportResult.Failed("Settings import requires a clean target with no providers, profiles, profile-provider links, or downstream integrations.");
            }

            var siteSettings = await db.SiteSettings.SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
            if (siteSettings is null)
                return SettingsImportResult.Failed("Target database does not contain the required SiteSettings singleton.");

            if (document.Notifications is not null)
            {
                await NotificationConfigurationService.EnsureSeededAsync(db, DateTime.UtcNow, cancellationToken);
                if (!await IsNotificationConfigurationCleanAsync(cancellationToken))
                    return SettingsImportResult.Failed("Settings import requires a clean target with no notification destinations, recipients or routes configured.");
            }

            ApplySiteSettings(siteSettings, document.SiteSettings);
            var now = DateTime.UtcNow;
            var providerIds = document.Providers.ToDictionary(x => x.SourceId, _ => Guid.NewGuid().ToString("N"), StringComparer.Ordinal);
            var profileIds = document.Profiles.ToDictionary(x => x.SourceId, _ => Guid.NewGuid().ToString("N"), StringComparer.Ordinal);

            db.Providers.AddRange(document.Providers.Select(x => new Provider
            {
                ProviderId = providerIds[x.SourceId], Name = x.Name, Enabled = x.Enabled, PlaylistUrl = x.PlaylistUrl,
                XmltvUrl = x.XmltvUrl, HeadersJson = x.HeadersJson, UserAgent = x.UserAgent, TimeoutSeconds = x.TimeoutSeconds,
                MaxConcurrentStreams = x.MaxConcurrentStreams, IncludeVod = x.IncludeVod, IncludeSeries = x.IncludeSeries,
                ForceMpegTs = x.ForceMpegTs, CleanRelayMode = x.CleanRelayMode, XtreamBaseUrl = x.XtreamBaseUrl,
                XtreamUsername = x.XtreamUsername, XtreamEncryptedPassword = x.XtreamEncryptedPassword,
                XtreamIncludeXmltv = x.XtreamIncludeXmltv, CreatedUtc = now, UpdatedUtc = now,
            }));
            db.Profiles.AddRange(document.Profiles.Select(x => new Profile
            {
                ProfileId = profileIds[x.SourceId], Name = x.Name, Enabled = x.Enabled, IsActive = x.IsActive,
                OutputName = x.OutputName, MergeMode = x.MergeMode, RefreshScheduleKindOverride = x.RefreshScheduleKindOverride,
                RefreshStartupCatchupOverride = x.RefreshStartupCatchupOverride, CreatedUtc = now, UpdatedUtc = now,
                MoviesMode = CatalogModes.IsValid(x.MoviesMode) ? x.MoviesMode : CatalogModes.All,
                SeriesMode = CatalogModes.IsValid(x.SeriesMode) ? x.SeriesMode : CatalogModes.All,
            }));
            db.ProfileProviders.AddRange(document.ProfileProviders.Select(x => new ProfileProvider
            {
                ProfileId = profileIds[x.ProfileSourceId], ProviderId = providerIds[x.ProviderSourceId], Priority = x.Priority, Enabled = x.Enabled,
            }));
            db.DownstreamIntegrations.AddRange(document.DownstreamIntegrations.Select(x => new DownstreamIntegration
            {
                DownstreamIntegrationId = Guid.NewGuid().ToString("N"), ProfileId = x.ProfileSourceId is null ? null : profileIds[x.ProfileSourceId],
                Name = x.Name, Kind = x.Kind, BaseUrl = x.BaseUrl, ApiKeyEncrypted = x.ApiKeyEncrypted,
                WebhookHeadersJson = x.WebhookHeadersJson, TriggerOnLineupUpdate = x.TriggerOnLineupUpdate,
                TriggerOnGuideUpdate = x.TriggerOnGuideUpdate, Enabled = x.Enabled, CreatedUtc = now, UpdatedUtc = now,
            }));

            var notificationCounts = document.Notifications is null
                ? 0
                : await ApplyNotificationsAsync(document.Notifications, now, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return SettingsImportResult.Succeeded(new Dictionary<string, int>
            {
                ["Notifications"] = notificationCounts,
                ["SiteSettings"] = 1,
                ["Providers"] = document.Providers.Count,
                ["Profiles"] = document.Profiles.Count,
                ["ProfileProviders"] = document.ProfileProviders.Count,
                ["DownstreamIntegrations"] = document.DownstreamIntegrations.Count,
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogWarning(ex, "Settings archive import failed.");
            return SettingsImportResult.Failed("Settings import failed without applying changes.");
        }
    }

    private async Task<bool> IsNotificationConfigurationCleanAsync(CancellationToken cancellationToken)
    {
        if (await db.NotificationRoutes.AnyAsync(x => x.DestinationId != null, cancellationToken)
            || await db.NotificationEmailRecipients.AnyAsync(cancellationToken))
            return false;

        var matrixConfigured = await db.NotificationMatrixSettings
            .AnyAsync(x => x.HomeserverUrl != null || x.RoomId != null || x.AccessTokenEncrypted != null, cancellationToken);
        var smtpConfigured = await db.NotificationSmtpSettings
            .AnyAsync(x => x.Host != null || x.SenderAddress != null || x.PasswordEncrypted != null, cancellationToken);
        return !matrixConfigured && !smtpConfigured;
    }

    /// <summary>
    /// Imports notification configuration as intent but leaves it inert: verification is cleared and the global gate requires
    /// an explicit activation, so a restored or cloned instance cannot send to copied destinations until re-tested and resumed.
    /// </summary>
    private async Task<int> ApplyNotificationsAsync(SettingsNotifications notifications, DateTime now, CancellationToken cancellationToken)
    {
        var settings = await db.NotificationSettings.SingleAsync(cancellationToken);
        var p = notifications.Policy;
        settings.FailureDelayMinutes = p.FailureDelayMinutes; settings.OverdueGraceMinutes = p.OverdueGraceMinutes;
        settings.ReminderIntervalHours = p.ReminderIntervalHours; settings.CoverageWarnHours = p.CoverageWarnHours;
        settings.CoverageWarnPercent = p.CoverageWarnPercent; settings.CoverageRecoverHours = p.CoverageRecoverHours;
        settings.CoverageRecoverPercent = p.CoverageRecoverPercent; settings.CoverageGapMinutes = p.CoverageGapMinutes;
        settings.RetentionDays = p.RetentionDays;
        settings.SendingEnabled = notifications.SendingEnabled;
        settings.RequiresActivation = true;
        settings.ActivationEpoch++;
        settings.Revision++;
        settings.UpdatedUtc = now;

        var targets = await db.NotificationDestinations
            .Include(x => x.Matrix).Include(x => x.Smtp).Include(x => x.Recipients)
            .ToDictionaryAsync(x => x.Kind, StringComparer.Ordinal, cancellationToken);
        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var imported in notifications.Destinations)
        {
            var destination = targets[imported.Kind];
            idMap[imported.SourceId] = destination.DestinationId;
            destination.Enabled = imported.Enabled;
            destination.ConfigRevision++;
            destination.VerifiedRevision = null;
            destination.VerifiedUtc = null;
            destination.VerificationStatus = NotificationVerificationStates.Unverified;
            destination.VerificationDetail = null;
            destination.UpdatedUtc = now;

            if (imported.Kind == NotificationProviderKinds.Matrix)
            {
                var matrix = destination.Matrix ??= new NotificationMatrixSettings { DestinationId = destination.DestinationId };
                matrix.HomeserverUrl = imported.HomeserverUrl;
                matrix.RoomId = imported.RoomId;
                matrix.AccessTokenEncrypted = imported.AccessTokenEncrypted;
                matrix.AllowInsecureHttp = imported.AllowInsecureHttp;
                matrix.BotUserId = null;
                matrix.DeviceId = null;
            }
            else
            {
                var smtp = destination.Smtp ??= new NotificationSmtpSettings { DestinationId = destination.DestinationId };
                smtp.Host = imported.Host; smtp.Port = imported.Port; smtp.TlsMode = imported.TlsMode ?? "starttls";
                smtp.AuthMode = imported.AuthMode ?? "password"; smtp.Username = imported.Username;
                smtp.PasswordEncrypted = imported.PasswordEncrypted; smtp.SenderAddress = imported.SenderAddress; smtp.SenderName = imported.SenderName;

                NotificationValidation.ValidateRecipients(imported.Recipients, out var recipients);
                for (var i = 0; i < recipients.Count; i++)
                {
                    db.NotificationEmailRecipients.Add(new NotificationEmailRecipient
                    {
                        RecipientId = Guid.NewGuid().ToString("N"), DestinationId = destination.DestinationId,
                        Address = recipients[i].Address, CanonicalKey = recipients[i].CanonicalKey, SortOrder = i,
                    });
                }
            }
        }

        var routes = await db.NotificationRoutes.ToDictionaryAsync(x => x.NotificationKey, StringComparer.Ordinal, cancellationToken);
        foreach (var imported in notifications.Routes)
        {
            var route = routes[imported.NotificationKey];
            route.DestinationId = imported.DestinationSourceId is not null ? idMap[imported.DestinationSourceId] : null;
            route.SendRecovery = imported.SendRecovery;
            route.SendReminders = imported.SendReminders;
            route.FailureDelayMinutes = imported.FailureDelayMinutes;
            route.ReminderIntervalHours = imported.ReminderIntervalHours;
            route.Revision++;
            route.UpdatedUtc = now;
        }

        return notifications.Destinations.Count + notifications.Routes.Count;
    }

    private async Task<SettingsDocument> CreateDocumentAsync(CancellationToken cancellationToken)
    {
        var siteSettings = await db.SiteSettings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
        var providers = await db.Providers.AsNoTracking().OrderBy(x => x.ProviderId).ToListAsync(cancellationToken);
        var profiles = await db.Profiles.AsNoTracking().OrderBy(x => x.ProfileId).ToListAsync(cancellationToken);
        var links = await db.ProfileProviders.AsNoTracking().OrderBy(x => x.ProfileId).ThenBy(x => x.ProviderId).ToListAsync(cancellationToken);
        var integrations = await db.DownstreamIntegrations.AsNoTracking().OrderBy(x => x.DownstreamIntegrationId).ToListAsync(cancellationToken);

        return new SettingsDocument
        {
            Notifications = await CreateNotificationsAsync(cancellationToken),
            SiteSettings = ToSettingsSiteSettings(siteSettings),
            Providers = providers.Select(x => new SettingsProvider
            {
                SourceId = x.ProviderId, Name = x.Name, Enabled = x.Enabled, PlaylistUrl = x.PlaylistUrl, XmltvUrl = x.XmltvUrl,
                HeadersJson = x.HeadersJson, UserAgent = x.UserAgent, TimeoutSeconds = x.TimeoutSeconds, MaxConcurrentStreams = x.MaxConcurrentStreams,
                IncludeVod = x.IncludeVod, IncludeSeries = x.IncludeSeries, ForceMpegTs = x.ForceMpegTs, CleanRelayMode = x.CleanRelayMode,
                XtreamBaseUrl = x.XtreamBaseUrl, XtreamUsername = x.XtreamUsername,
                XtreamEncryptedPassword = RewrapSecret(x.XtreamEncryptedPassword), XtreamIncludeXmltv = x.XtreamIncludeXmltv,
            }).ToList(),
            Profiles = profiles.Select(x => new SettingsProfile
            {
                SourceId = x.ProfileId, Name = x.Name, Enabled = x.Enabled, IsActive = x.IsActive, OutputName = x.OutputName,
                MergeMode = x.MergeMode, RefreshScheduleKindOverride = x.RefreshScheduleKindOverride,
                RefreshStartupCatchupOverride = x.RefreshStartupCatchupOverride, MoviesMode = x.MoviesMode, SeriesMode = x.SeriesMode,
            }).ToList(),
            ProfileProviders = links.Select(x => new SettingsProfileProvider
            {
                ProfileSourceId = x.ProfileId, ProviderSourceId = x.ProviderId, Priority = x.Priority, Enabled = x.Enabled,
            }).ToList(),
            DownstreamIntegrations = integrations.Select(x => new SettingsDownstreamIntegration
            {
                SourceId = x.DownstreamIntegrationId, ProfileSourceId = x.ProfileId, Name = x.Name, Kind = x.Kind, BaseUrl = x.BaseUrl,
                ApiKeyEncrypted = RewrapSecret(x.ApiKeyEncrypted), WebhookHeadersJson = x.WebhookHeadersJson,
                TriggerOnLineupUpdate = x.TriggerOnLineupUpdate, TriggerOnGuideUpdate = x.TriggerOnGuideUpdate, Enabled = x.Enabled,
            }).ToList(),
        };
    }

    private async Task<SettingsNotifications?> CreateNotificationsAsync(CancellationToken cancellationToken)
    {
        var settings = await db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (settings is null)
            return null;

        var destinations = await db.NotificationDestinations.AsNoTracking()
            .Include(x => x.Matrix).Include(x => x.Smtp).Include(x => x.Recipients)
            .OrderBy(x => x.Kind)
            .ToListAsync(cancellationToken);
        var routes = await db.NotificationRoutes.AsNoTracking().OrderBy(x => x.NotificationKey).ToListAsync(cancellationToken);

        var exported = new List<SettingsNotificationDestination>();
        foreach (var d in destinations)
        {
            var configured = d.Kind == NotificationProviderKinds.Matrix
                ? !string.IsNullOrWhiteSpace(d.Matrix?.HomeserverUrl) || !string.IsNullOrWhiteSpace(d.Matrix?.RoomId)
                : !string.IsNullOrWhiteSpace(d.Smtp?.Host) || d.Recipients.Count > 0;
            if (!configured)
                continue;

            exported.Add(new SettingsNotificationDestination
            {
                SourceId = d.DestinationId, Kind = d.Kind, Enabled = d.Enabled,
                HomeserverUrl = d.Matrix?.HomeserverUrl, RoomId = d.Matrix?.RoomId,
                AccessTokenEncrypted = RewrapSecret(d.Matrix?.AccessTokenEncrypted), AllowInsecureHttp = d.Matrix?.AllowInsecureHttp ?? false,
                Host = d.Smtp?.Host, Port = d.Smtp?.Port ?? 587, TlsMode = d.Smtp?.TlsMode, AuthMode = d.Smtp?.AuthMode,
                Username = d.Smtp?.Username, PasswordEncrypted = RewrapSecret(d.Smtp?.PasswordEncrypted),
                SenderAddress = d.Smtp?.SenderAddress, SenderName = d.Smtp?.SenderName,
                Recipients = d.Recipients.OrderBy(r => r.SortOrder).Select(r => r.Address).ToList(),
            });
        }

        var exportedIds = exported.Select(x => x.SourceId).ToHashSet(StringComparer.Ordinal);
        var exportedRoutes = routes
            .Where(r => r.DestinationId is not null || !r.SendRecovery || !r.SendReminders || r.FailureDelayMinutes is not null || r.ReminderIntervalHours is not null)
            .Select(r => new SettingsNotificationRoute
            {
                NotificationKey = r.NotificationKey,
                DestinationSourceId = r.DestinationId is not null && exportedIds.Contains(r.DestinationId) ? r.DestinationId : null,
                SendRecovery = r.SendRecovery, SendReminders = r.SendReminders,
                FailureDelayMinutes = r.FailureDelayMinutes, ReminderIntervalHours = r.ReminderIntervalHours,
            })
            .ToList();

        return new SettingsNotifications
        {
            SendingEnabled = settings.SendingEnabled,
            Policy = new SettingsNotificationPolicy
            {
                FailureDelayMinutes = settings.FailureDelayMinutes, OverdueGraceMinutes = settings.OverdueGraceMinutes,
                ReminderIntervalHours = settings.ReminderIntervalHours, CoverageWarnHours = settings.CoverageWarnHours,
                CoverageWarnPercent = settings.CoverageWarnPercent, CoverageRecoverHours = settings.CoverageRecoverHours,
                CoverageRecoverPercent = settings.CoverageRecoverPercent, CoverageGapMinutes = settings.CoverageGapMinutes,
                RetentionDays = settings.RetentionDays,
            },
            Destinations = exported,
            Routes = exportedRoutes,
        };
    }

    private string? RewrapSecret(string? encryptedValue)
    {
        if (encryptedValue is null)
            return null;
        return encryption.Encrypt(encryption.Decrypt(encryptedValue));
    }

    private IReadOnlyList<string> ValidateEncryptedValues(SettingsDocument document, SettingsArchiveManifest manifest)
    {
        var encryptedValues = document.Providers.Select(x => x.XtreamEncryptedPassword)
            .Concat(document.DownstreamIntegrations.Select(x => x.ApiKeyEncrypted))
            .Concat(document.Notifications?.Destinations.Select(x => x.AccessTokenEncrypted) ?? [])
            .Concat(document.Notifications?.Destinations.Select(x => x.PasswordEncrypted) ?? [])
            .Where(x => x is not null)
            .Cast<string>()
            .ToList();
        if (encryptedValues.Count == 0)
            return [];
        if (manifest.EncryptionKeyId is null || manifest.EncryptionKeyFingerprint is null)
            return ["Settings archive contains encrypted values but does not identify its encryption key."];

        foreach (var value in encryptedValues)
        {
            try
            {
                _ = encryption.Decrypt(value);
            }
            catch (Exception)
            {
                return ["Settings archive contains an encrypted value that cannot be decrypted with the configured key ring."];
            }
        }

        return [];
    }

    private static IReadOnlyList<string> ValidateDocument(SettingsDocument document)
    {
        var errors = new List<string>();
        if (!SettingsArchiveFormat.IsSupportedDocumentVersion(document.DocumentVersion))
            errors.Add($"Unsupported settings document version '{document.DocumentVersion}'.");
        if (document.DocumentVersion == 1 && document.Notifications is not null)
            errors.Add("A version 1 settings document cannot contain notification configuration.");
        if (document.SiteSettings is null)
            errors.Add("Settings document is missing SiteSettings.");
        ValidateIds(document.Providers.Select(x => x.SourceId), "provider", errors);
        ValidateIds(document.Profiles.Select(x => x.SourceId), "profile", errors);
        ValidateIds(document.DownstreamIntegrations.Select(x => x.SourceId), "downstream integration", errors);
        ValidateUniqueNames(document.Providers.Select(x => x.Name), "provider", errors);
        ValidateUniqueNames(document.Profiles.Select(x => x.Name), "profile", errors);

        var providerIds = document.Providers.Select(x => x.SourceId).ToHashSet(StringComparer.Ordinal);
        var profileIds = document.Profiles.Select(x => x.SourceId).ToHashSet(StringComparer.Ordinal);
        foreach (var link in document.ProfileProviders)
        {
            if (!profileIds.Contains(link.ProfileSourceId) || !providerIds.Contains(link.ProviderSourceId))
                errors.Add("A profile-provider link references a provider or profile outside this settings archive.");
        }
        if (document.ProfileProviders
            .GroupBy(x => (x.ProfileSourceId ?? string.Empty, x.ProviderSourceId ?? string.Empty))
            .Any(x => x.Count() > 1))
        {
            errors.Add("Settings document contains duplicate profile-provider links.");
        }
        foreach (var integration in document.DownstreamIntegrations)
        {
            if (integration.ProfileSourceId is not null && !profileIds.Contains(integration.ProfileSourceId))
                errors.Add("A downstream integration references a profile outside this settings archive.");
        }
        if (document.Profiles.Count(x => x.IsActive) > 1)
            errors.Add("Settings document contains more than one active profile.");
        if (document.Notifications is not null)
            errors.AddRange(ValidateNotifications(document.Notifications));
        return errors;
    }

    private static IReadOnlyList<string> ValidateNotifications(SettingsNotifications notifications)
    {
        var errors = new List<string>();
        if (notifications.Policy is null || notifications.Destinations is null || notifications.Routes is null)
            return ["Settings document contains an invalid notification section."];

        var policy = notifications.Policy;
        var policyErrors = NotificationValidation.ValidatePolicy(new NotificationSettings
        {
            FailureDelayMinutes = policy.FailureDelayMinutes, OverdueGraceMinutes = policy.OverdueGraceMinutes,
            ReminderIntervalHours = policy.ReminderIntervalHours, CoverageWarnHours = policy.CoverageWarnHours,
            CoverageWarnPercent = policy.CoverageWarnPercent, CoverageRecoverHours = policy.CoverageRecoverHours,
            CoverageRecoverPercent = policy.CoverageRecoverPercent, CoverageGapMinutes = policy.CoverageGapMinutes,
            RetentionDays = policy.RetentionDays,
        });
        if (!policyErrors.IsValid)
            errors.Add("Settings document contains invalid notification policy values.");

        ValidateIds(notifications.Destinations.Select(x => x.SourceId), "notification destination", errors);
        if (notifications.Destinations.GroupBy(x => x.Kind, StringComparer.Ordinal).Any(g => g.Count() > 1))
            errors.Add("Settings document contains more than one notification destination of the same kind.");

        foreach (var destination in notifications.Destinations)
        {
            if (destination.Kind == NotificationProviderKinds.Matrix)
            {
                var matrix = new NotificationMatrixSettings
                {
                    HomeserverUrl = destination.HomeserverUrl, RoomId = destination.RoomId, AllowInsecureHttp = destination.AllowInsecureHttp,
                };
                // Plain HTTP is a lab-only runtime gate; it is judged where the setup is saved and tested, not at import.
                if (!NotificationValidation.ValidateMatrix(matrix, destination.AccessTokenEncrypted is not null, insecureHttpPermitted: destination.AllowInsecureHttp).IsValid)
                    errors.Add("A Matrix notification destination in the settings document is invalid.");
            }
            else if (destination.Kind == NotificationProviderKinds.Smtp)
            {
                var smtp = new NotificationSmtpSettings
                {
                    Host = destination.Host, Port = destination.Port, TlsMode = destination.TlsMode ?? string.Empty,
                    AuthMode = destination.AuthMode ?? string.Empty, Username = destination.Username,
                    SenderAddress = destination.SenderAddress, SenderName = destination.SenderName,
                };
                if (!NotificationValidation.ValidateSmtp(smtp, destination.PasswordEncrypted is not null).IsValid
                    || !NotificationValidation.ValidateRecipients(destination.Recipients ?? [], out _).IsValid)
                    errors.Add("An SMTP notification destination in the settings document is invalid.");
            }
            else
            {
                errors.Add($"Unsupported notification destination kind '{destination.Kind}'.");
            }
        }

        var destinationIds = notifications.Destinations.Select(x => x.SourceId).ToHashSet(StringComparer.Ordinal);
        if (notifications.Routes.GroupBy(x => x.NotificationKey, StringComparer.Ordinal).Any(g => g.Count() > 1))
            errors.Add("Settings document contains duplicate notification routes.");
        foreach (var route in notifications.Routes)
        {
            if (!NotificationCatalog.IsKnown(route.NotificationKey))
                errors.Add($"Unknown notification '{route.NotificationKey}' in the settings document.");
            if (route.DestinationSourceId is not null && !destinationIds.Contains(route.DestinationSourceId))
                errors.Add("A notification route references a destination outside this settings archive.");
            if (route.FailureDelayMinutes is < 0 or > 1440 || route.ReminderIntervalHours is < 1 or > 168)
                errors.Add("A notification route has an out-of-range threshold.");
        }

        return errors;
    }

    private static void ValidateIds(IEnumerable<string> values, string entityName, List<string> errors)
    {
        var ids = values.ToList();
        if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            errors.Add($"Settings document contains blank or duplicate {entityName} source IDs.");
    }

    private static void ValidateUniqueNames(IEnumerable<string> values, string entityName, List<string> errors)
    {
        var names = values.ToList();
        if (names.Any(string.IsNullOrWhiteSpace) || names.Distinct(StringComparer.Ordinal).Count() != names.Count)
            errors.Add($"Settings document contains blank or duplicate {entityName} names.");
    }

    internal static byte[] EncryptPayload(SettingsArchivePayload payload, string passphrase)
    {
        ValidatePassphrase(passphrase);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var header = new SettingsArchiveHeader
        {
            FormatIdentifier = SettingsArchiveFormat.Identifier,
            FormatVersion = SettingsArchiveFormat.CurrentVersion,
            Scope = "settings",
            Kdf = "argon2id",
            MemoryKiB = ArgonMemoryKiB,
            Iterations = ArgonIterations,
            Parallelism = ArgonParallelism,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
        };
        var aad = SerializeHeader(header);
        var key = DeriveKey(passphrase, salt, header);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];

        try
        {
            using var cipher = new AesGcm(key, TagBytes);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return JsonSerializer.SerializeToUtf8Bytes(new EncryptedSettingsArchive
            {
                Header = header,
                Ciphertext = Convert.ToBase64String(ciphertext),
                Tag = Convert.ToBase64String(tag),
            }, JsonOptions);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(aad);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    private static SettingsArchivePayload DecryptPayload(EncryptedSettingsArchive archive, string passphrase)
    {
        var salt = Convert.FromBase64String(archive.Header.Salt);
        var nonce = Convert.FromBase64String(archive.Header.Nonce);
        var ciphertext = Convert.FromBase64String(archive.Ciphertext);
        var tag = Convert.FromBase64String(archive.Tag);
        if (salt.Length != SaltBytes || nonce.Length != NonceBytes || tag.Length != TagBytes)
            throw new CryptographicException("Settings archive cryptographic material has an invalid length.");

        var aad = SerializeHeader(archive.Header);
        var key = DeriveKey(passphrase, salt, archive.Header);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var cipher = new AesGcm(key, TagBytes);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return JsonSerializer.Deserialize<SettingsArchivePayload>(plaintext, JsonOptions)
                ?? throw new JsonException("Settings archive payload is empty.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(aad);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static bool ValidateHeader(SettingsArchiveHeader header)
        => string.Equals(header.FormatIdentifier, SettingsArchiveFormat.Identifier, StringComparison.Ordinal)
            && header.FormatVersion == SettingsArchiveFormat.CurrentVersion
            && string.Equals(header.Scope, "settings", StringComparison.Ordinal)
            && string.Equals(header.Kdf, "argon2id", StringComparison.Ordinal)
            && header.MemoryKiB == ArgonMemoryKiB
            && header.Iterations == ArgonIterations
            && header.Parallelism == ArgonParallelism;

    private static byte[] SerializeHeader(SettingsArchiveHeader header) =>
        JsonSerializer.SerializeToUtf8Bytes(header, JsonOptions);

    private static byte[] DeriveKey(string passphrase, byte[] salt, SettingsArchiveHeader header)
    {
        var password = Encoding.UTF8.GetBytes(passphrase);
        var key = new byte[KeyBytes];
        var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithSalt(salt)
            .WithMemoryAsKB(header.MemoryKiB)
            .WithIterations(header.Iterations)
            .WithParallelism(header.Parallelism)
            .Build();

        try
        {
            var generator = new Argon2BytesGenerator();
            generator.Init(parameters);
            generator.GenerateBytes(password, key);
            return key;
        }
        finally
        {
            parameters.Clear();
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static void ValidatePassphrase(string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 12)
            throw new InvalidOperationException("A settings archive passphrase must contain at least 12 characters.");
    }

    private static SettingsSiteSettings ToSettingsSiteSettings(SiteSettings source) => new()
    {
        StreamingEnabled = source.StreamingEnabled, StreamMaxConcurrentSessions = source.StreamMaxConcurrentSessions,
        StreamIdleGraceSeconds = source.StreamIdleGraceSeconds, StreamIdleGraceHardCapSeconds = source.StreamIdleGraceHardCapSeconds,
        StreamBufferMaxBytesPerSession = source.StreamBufferMaxBytesPerSession, StreamBufferMaxBytesHardCap = source.StreamBufferMaxBytesHardCap,
        StreamBufferReadChunkSizeBytes = source.StreamBufferReadChunkSizeBytes,
        StreamReconnectReadStallTimeoutSeconds = source.StreamReconnectReadStallTimeoutSeconds,
        StreamReconnectOutageWindowSeconds = source.StreamReconnectOutageWindowSeconds,
        StreamReconnectConnectTimeoutSeconds = source.StreamReconnectConnectTimeoutSeconds, HdhrEnabled = source.HdhrEnabled,
        HdhrTunerCountOverride = source.HdhrTunerCountOverride, HdhrAdvertisedBaseUrl = source.HdhrAdvertisedBaseUrl,
        HdhrDiscoveryEnabled = source.HdhrDiscoveryEnabled, HdhrSsdpEnabled = source.HdhrSsdpEnabled,
        HdhrSiliconDustDiscoveryEnabled = source.HdhrSiliconDustDiscoveryEnabled, HdhrFriendlyName = source.HdhrFriendlyName,
        HdhrAllowedNetworks = source.HdhrAllowedNetworks, GeneratedHlsEnabled = source.GeneratedHlsEnabled,
        GeneratedHlsFfmpegPath = source.GeneratedHlsFfmpegPath, RefreshScheduleKind = source.RefreshScheduleKind,
        RefreshStartupCatchup = source.RefreshStartupCatchup, EventRetentionDays = source.EventRetentionDays,
        ObservabilityMetricsEnabled = source.ObservabilityMetricsEnabled, ObservabilityMetricsMode = source.ObservabilityMetricsMode,
        ObservabilityMetricsEnableChannelLabels = source.ObservabilityMetricsEnableChannelLabels,
        ObservabilityMetricsLocalAllowedCidrs = source.ObservabilityMetricsLocalAllowedCidrs,
        XtreamCompatibilityEnabled = source.XtreamCompatibilityEnabled, LoginMaxStreams = source.LoginMaxStreams,
    };

    private static void ApplySiteSettings(SiteSettings target, SettingsSiteSettings source)
    {
        target.StreamingEnabled = source.StreamingEnabled; target.StreamMaxConcurrentSessions = source.StreamMaxConcurrentSessions;
        target.StreamIdleGraceSeconds = source.StreamIdleGraceSeconds; target.StreamIdleGraceHardCapSeconds = source.StreamIdleGraceHardCapSeconds;
        target.StreamBufferMaxBytesPerSession = source.StreamBufferMaxBytesPerSession; target.StreamBufferMaxBytesHardCap = source.StreamBufferMaxBytesHardCap;
        target.StreamBufferReadChunkSizeBytes = source.StreamBufferReadChunkSizeBytes;
        target.StreamReconnectReadStallTimeoutSeconds = source.StreamReconnectReadStallTimeoutSeconds;
        target.StreamReconnectOutageWindowSeconds = source.StreamReconnectOutageWindowSeconds;
        target.StreamReconnectConnectTimeoutSeconds = source.StreamReconnectConnectTimeoutSeconds; target.HdhrEnabled = source.HdhrEnabled;
        target.HdhrTunerCountOverride = source.HdhrTunerCountOverride; target.HdhrAdvertisedBaseUrl = source.HdhrAdvertisedBaseUrl;
        target.HdhrDiscoveryEnabled = source.HdhrDiscoveryEnabled; target.HdhrSsdpEnabled = source.HdhrSsdpEnabled;
        target.HdhrSiliconDustDiscoveryEnabled = source.HdhrSiliconDustDiscoveryEnabled; target.HdhrFriendlyName = source.HdhrFriendlyName;
        target.HdhrAllowedNetworks = source.HdhrAllowedNetworks; target.GeneratedHlsEnabled = source.GeneratedHlsEnabled;
        target.GeneratedHlsFfmpegPath = source.GeneratedHlsFfmpegPath; target.RefreshScheduleKind = source.RefreshScheduleKind;
        target.RefreshStartupCatchup = source.RefreshStartupCatchup; target.EventRetentionDays = source.EventRetentionDays;
        target.ObservabilityMetricsEnabled = source.ObservabilityMetricsEnabled; target.ObservabilityMetricsMode = source.ObservabilityMetricsMode;
        target.ObservabilityMetricsEnableChannelLabels = source.ObservabilityMetricsEnableChannelLabels;
        target.ObservabilityMetricsLocalAllowedCidrs = source.ObservabilityMetricsLocalAllowedCidrs;
        target.XtreamCompatibilityEnabled = source.XtreamCompatibilityEnabled; target.LoginMaxStreams = Math.Clamp(source.LoginMaxStreams, 0, LoginService.MaxStreamLimit);
    }

    private static void SetOwnerOnlyPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
