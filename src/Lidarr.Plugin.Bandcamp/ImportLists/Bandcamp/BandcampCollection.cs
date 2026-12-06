using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentValidation.Results;
using NLog;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.MetadataSource.SkyHook;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.ThingiProvider;

namespace NzbDrone.Core.ImportLists.Bandcamp
{
    public class BandcampCollection : ImportListBase<BandcampCollectionSettings>
    {
        private static readonly Regex ArtistPunctuation = new(@"[^\p{L}\p{M}\p{N}\s]+", RegexOptions.Compiled);
        private static readonly Regex NameWhitespace = new(@"\s+", RegexOptions.Compiled);

        private const string MonitoringRequired = "Set Monitor to Specific Album and Monitor New Albums to None for Bandcamp Collection.";

        private readonly BandcampApiClient _apiClient;
        private readonly IBandcampSessionProviderRegistry _sessions;
        private readonly IServiceProvider _services;

        public BandcampCollection(BandcampApiClient apiClient,
                                  IBandcampSessionProviderRegistry sessions,
                                  IServiceProvider services,
                                  IImportListStatusService importListStatusService,
                                  IConfigService configService,
                                  IParsingService parsingService,
                                  Logger logger)
            : base(importListStatusService, configService, parsingService, logger)
        {
            _apiClient = apiClient;
            _sessions = sessions;
            _services = services;
        }

        public override string Name => "Bandcamp Collection";
        public override ImportListType ListType => ImportListType.Other;
        public override TimeSpan MinRefreshInterval => TimeSpan.FromMinutes(15);

        public override IEnumerable<ProviderDefinition> DefaultDefinitions
        {
            get
            {
                yield return new ImportListDefinition
                {
                    Implementation = nameof(BandcampCollection),
                    ConfigContract = nameof(BandcampCollectionSettings),
                    Settings = new BandcampCollectionSettings(),
                    ShouldMonitor = ImportListMonitorType.SpecificAlbum,
                    ShouldMonitorExisting = true,
                    MonitorNewItems = NewItemMonitorTypes.None
                };
            }
        }

        public override IList<ImportListItemInfo> Fetch()
        {
            if (!HasPurchaseOnlyMonitoring())
            {
                throw new InvalidOperationException(MonitoringRequired);
            }

            var purchases = FetchPurchasesAsync().GetAwaiter().GetResult();
            var artists = new Dictionary<string, (ArtistMetadata? Artist, bool SearchFailed)>(StringComparer.OrdinalIgnoreCase);
            var artistAlbums = new Dictionary<string, Dictionary<string, Album?>?>(StringComparer.OrdinalIgnoreCase);
            var metadataProfileId = ((ImportListDefinition)Definition).MetadataProfileId;
            var importedAlbums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<ImportListItemInfo>();
            var unmatched = new List<string>();

            // Lidarr's metadata search depends on the factory that constructs this list.
            // Resolve it only when a fetch needs to match a purchase.
            ISearchForNewArtist? artistSearch = null;
            ISearchForNewAlbum? albumSearch = null;
            IProvideArtistInfo? artistInfo = null;

            foreach (var purchase in purchases)
            {
                var artistName = purchase.BandName?.Trim();
                var albumTitle = purchase.Title?.Trim();
                if (string.IsNullOrEmpty(artistName) || string.IsNullOrEmpty(albumTitle))
                {
                    AddUnmatched(unmatched, purchase, "missing artist or album name");
                    continue;
                }

                if (!artists.TryGetValue(artistName, out var artistLookup))
                {
                    artistSearch ??= GetMetadataService<ISearchForNewArtist>();
                    try
                    {
                        artistLookup = (FindArtist(artistSearch, artistName), false);
                    }
                    catch (SkyHookException ex) when (ex.GetBaseException() is not OperationCanceledException)
                    {
                        artistLookup = (null, true);
                    }

                    artists.Add(artistName, artistLookup);
                }

                if (artistLookup.Artist is not { } artist)
                {
                    AddUnmatched(unmatched, purchase, artistLookup.SearchFailed ? "artist metadata search failed" : "no unique exact artist match");
                    continue;
                }

                var normalizedTitle = NormalizeAlbumTitle(albumTitle);
                albumSearch ??= GetMetadataService<ISearchForNewAlbum>();
                Album? album;
                try
                {
                    album = FindAlbum(albumSearch, albumTitle, normalizedTitle, artist);
                }
                catch (SkyHookException ex) when (ex.GetBaseException() is not OperationCanceledException)
                {
                    AddUnmatched(unmatched, purchase, "album metadata search failed");
                    continue;
                }

                if (album == null)
                {
                    if (!artistAlbums.TryGetValue(artist.ForeignArtistId, out var titles))
                    {
                        artistInfo ??= GetMetadataService<IProvideArtistInfo>();
                        titles = LoadArtistAlbumTitles(artistInfo, artist.ForeignArtistId, metadataProfileId);
                        artistAlbums.Add(artist.ForeignArtistId, titles);
                    }

                    titles?.TryGetValue(normalizedTitle, out album);
                }

                if (album == null)
                {
                    AddUnmatched(unmatched, purchase, "no unique exact album match");
                    continue;
                }

                if (importedAlbums.Add(album.ForeignAlbumId))
                {
                    items.Add(new ImportListItemInfo
                    {
                        ImportListId = Definition.Id,
                        ImportList = Definition.Name,
                        Artist = artist.Name,
                        ArtistMusicBrainzId = artist.ForeignArtistId,
                        Album = album.Title,
                        AlbumMusicBrainzId = album.ForeignAlbumId,
                        ReleaseDate = DateTime.TryParse(purchase.ReleaseDate, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var releaseDate)
                            ? releaseDate : album.ReleaseDate.GetValueOrDefault()
                    });
                }
            }

            if (unmatched.Count > 0)
            {
                _logger.Info("Bandcamp Collection skipped {0} unmatched purchase(s): {1}", unmatched.Count, string.Join("; ", unmatched));
            }

            return items;
        }

        protected override void Test(List<ValidationFailure> failures)
        {
            failures.AddRange(Settings.Validate().Errors);
            if (!HasPurchaseOnlyMonitoring())
            {
                failures.Add(new ValidationFailure(string.Empty, MonitoringRequired));
            }

            if (failures.Count == 0)
            {
                TestCollectionAsync().GetAwaiter().GetResult();
            }
        }

        private bool HasPurchaseOnlyMonitoring() =>
            Definition is ImportListDefinition
            {
                ShouldMonitor: ImportListMonitorType.SpecificAlbum,
                MonitorNewItems: NewItemMonitorTypes.None
            };

        private async Task<List<BandcampCollectionItem>> FetchPurchasesAsync()
        {
            var session = await GetSessionAsync().ConfigureAwait(false);
            using var observation = _apiClient.ObserveSession(session);
            return await _apiClient.GetPurchasedAlbumsAsync(session.Cookies, session.FanId).ConfigureAwait(false);
        }

        private async Task TestCollectionAsync()
        {
            var session = await GetSessionAsync().ConfigureAwait(false);
            using var observation = _apiClient.ObserveSession(session);
            await _apiClient.ValidateCollectionAsync(session.Cookies, session.FanId).ConfigureAwait(false);
        }

        private async Task<BandcampSession> GetSessionAsync()
        {
            if (!string.IsNullOrWhiteSpace(Settings.AuthConfiguration))
            {
                var provider = _sessions.GetNamed(Settings.AuthConfiguration);
                if (provider == null)
                {
                    throw new DownloadException(BandcampSessionProblem.ConfigurationMissing.Description);
                }

                return await provider.GetSessionAsync().ConfigureAwait(false) ?? throw new DownloadException(provider.State.Description);
            }

            var cookies = Settings.Cookies;
            var fanId = await _apiClient.ResolveFanIdAsync(cookies).ConfigureAwait(false);
            return fanId is long id ? new BandcampSession(cookies, id) : throw new DownloadException("Could not verify Bandcamp identity cookie.");
        }

        private T GetMetadataService<T>() where T : class =>
            _services.GetService(typeof(T)) as T ??
            throw new InvalidOperationException($"Lidarr did not register {typeof(T).Name}.");

        private static ArtistMetadata? FindArtist(ISearchForNewArtist artistSearch, string name)
        {
            var normalizedName = NormalizeArtist(name);
            if (normalizedName.Length == 0)
            {
                return null;
            }

            ArtistMetadata? match = null;
            foreach (var candidate in artistSearch.SearchForNewArtist(name))
            {
                var metadata = candidate.Metadata?.Value;
                if (metadata == null || string.IsNullOrWhiteSpace(metadata.ForeignArtistId) ||
                    !string.Equals(normalizedName, NormalizeArtist(metadata.Name), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (match != null && !string.Equals(match.ForeignArtistId, metadata.ForeignArtistId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                match = metadata;
            }

            return match;
        }

        private static Album? FindAlbum(ISearchForNewAlbum albumSearch, string title, string normalizedTitle, ArtistMetadata artist)
        {
            Album? match = null;
            foreach (var candidate in albumSearch.SearchForNewAlbum(title, artist.Name))
            {
                if (string.IsNullOrWhiteSpace(candidate.ForeignAlbumId) ||
                    !string.Equals(artist.ForeignArtistId, candidate.ArtistMetadata?.Value?.ForeignArtistId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(normalizedTitle, NormalizeAlbumTitle(candidate.Title), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (match != null && !string.Equals(match.ForeignAlbumId, candidate.ForeignAlbumId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                match = candidate;
            }

            return match;
        }

        private static Dictionary<string, Album?>? LoadArtistAlbumTitles(IProvideArtistInfo artistInfo, string artistId, int metadataProfileId)
        {
            Artist artist;
            try
            {
                artist = artistInfo.GetArtistInfo(artistId, metadataProfileId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && ex.GetBaseException() is not OperationCanceledException)
            {
                // The caller caches the failure and reports each affected purchase as unmatched.
                return null;
            }

            if (!string.Equals(artist?.Metadata?.Value?.ForeignArtistId, artistId, StringComparison.OrdinalIgnoreCase) ||
                artist?.Albums?.Value is not { } albums)
            {
                return null;
            }

            var titles = new Dictionary<string, Album?>(StringComparer.OrdinalIgnoreCase);
            foreach (var album in albums)
            {
                var title = NormalizeAlbumTitle(album.Title);
                if (title.Length == 0 || string.IsNullOrWhiteSpace(album.ForeignAlbumId))
                {
                    continue;
                }

                if (!titles.TryAdd(title, album) &&
                    !string.Equals(titles[title]?.ForeignAlbumId, album.ForeignAlbumId, StringComparison.OrdinalIgnoreCase))
                {
                    titles[title] = null;
                }
            }

            return titles;
        }

        private static string NormalizeAlbumTitle(string? title) =>
            string.IsNullOrWhiteSpace(title) ? string.Empty : NameWhitespace.Replace(title.Trim().Normalize(), " ");

        private static string NormalizeArtist(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            var normalized = NameWhitespace.Replace(ArtistPunctuation.Replace(name.Replace("&", " and "), string.Empty), " ").Trim();
            return normalized.StartsWith("the ", StringComparison.OrdinalIgnoreCase) ? normalized[4..] : normalized;
        }

        private static void AddUnmatched(List<string> unmatched, BandcampCollectionItem purchase, string reason)
        {
            var artist = purchase.BandName?.ReplaceLineEndings(" ") ?? "(unknown artist)";
            var album = purchase.Title?.ReplaceLineEndings(" ") ?? "(unknown album)";
            unmatched.Add($"{artist} / {album} ({reason})");
        }
    }
}
