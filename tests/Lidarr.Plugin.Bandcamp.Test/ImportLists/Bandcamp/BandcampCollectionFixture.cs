using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using DryIoc;
using Moq;
using NLog;
using NLog.Config;
using NLog.Targets;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Composition.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Http.Bandcamp;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.ImportLists.Bandcamp;
using NzbDrone.Core.Indexers.Bandcamp;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.MetadataSource.SkyHook;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Core.RootFolders;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.ImportLists.Bandcamp
{
    public class BandcampCollectionFixture : IDisposable
    {
        private const string ArtistId = "10000000-0000-0000-0000-000000000001";
        private const string OtherArtistId = "10000000-0000-0000-0000-000000000002";
        private const string AlbumId = "20000000-0000-0000-0000-000000000001";
        private const string OtherAlbumId = "20000000-0000-0000-0000-000000000002";

        private readonly Mock<IHttpClient> _http = new(MockBehavior.Strict);
        private readonly Mock<ISearchForNewArtist> _artists = new(MockBehavior.Strict);
        private readonly Mock<ISearchForNewAlbum> _albums = new(MockBehavior.Strict);
        private readonly Mock<IProvideArtistInfo> _artistInfo = new(MockBehavior.Strict);
        private readonly Mock<IBandcampSessionProviderRegistry> _sessions = new(MockBehavior.Strict);
        private readonly LogFactory _logs = new();
        private readonly MemoryTarget _info = new() { Layout = "${message}" };
        private readonly BandcampCollection _list;
        private readonly ImportListDefinition _definition;

        public BandcampCollectionFixture()
        {
            var logging = new LoggingConfiguration();
            logging.AddRule(LogLevel.Info, LogLevel.Info, _info);
            _logs.Configuration = logging;
            var logger = _logs.GetLogger(nameof(BandcampCollection));
            var apiClient = new BandcampApiClient(new BandcampHttpClient(_http.Object, logger), logger);
            var services = new Mock<IServiceProvider>(MockBehavior.Strict);
            services.Setup(x => x.GetService(typeof(ISearchForNewArtist))).Returns(_artists.Object);
            services.Setup(x => x.GetService(typeof(ISearchForNewAlbum))).Returns(_albums.Object);
            services.Setup(x => x.GetService(typeof(IProvideArtistInfo))).Returns(_artistInfo.Object);
            _list = new BandcampCollection(apiClient, _sessions.Object, services.Object,
                Mock.Of<IImportListStatusService>(), Mock.Of<IConfigService>(), Mock.Of<IParsingService>(), logger);
            _definition = Assert.IsType<ImportListDefinition>(Assert.Single(_list.DefaultDefinitions));
            _definition.Id = 7;
            _definition.Name = "Purchases";
            _list.Definition = _definition;
        }

        [Fact]
        public void LidarrContainerResolvesImportListFactoryWithBandcampCollection()
        {
            using var container = new Container(rules => rules.WithNzbDroneRules())
                .AutoAddServices([typeof(BandcampCollection).Assembly]);

            // Keep the real core dependency chain; supply only its unrelated infrastructure.
            container.Register<IImportListFactory, ImportListFactory>(Reuse.Singleton);
            container.Register<IMetadataProfileService, MetadataProfileService>(Reuse.Singleton);
            container.Register<ISearchForNewArtist, SkyHookProxy>(Reuse.Singleton);
            container.Register<ISearchForNewAlbum, SkyHookProxy>(Reuse.Singleton);
            container.Register<IProvideArtistInfo, SkyHookProxy>(Reuse.Singleton);

            var services = new Mock<IServiceProvider>(MockBehavior.Strict);
            services.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type serviceType) => container.Resolve(serviceType));
            container.RegisterInstance(services.Object, IfAlreadyRegistered.Replace);
            var logger = _logs.GetLogger(nameof(BandcampCollection));
            container.RegisterInstance(logger, IfAlreadyRegistered.Replace);
            container.RegisterInstance(new BandcampApiClient(new BandcampHttpClient(_http.Object, logger), logger), IfAlreadyRegistered.Replace);
            container.RegisterInstance(_sessions.Object, IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IImportListStatusService>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IImportListRepository>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IConfigService>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IParsingService>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IEventAggregator>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(_http.Object, IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IMetadataRequestBuilder>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IArtistService>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IAlbumService>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<ICacheManager>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IMetadataProfileRepository>(), IfAlreadyRegistered.Replace);
            container.RegisterInstance(Mock.Of<IRootFolderService>(), IfAlreadyRegistered.Replace);

            var factory = container.Resolve<IImportListFactory>();
            var definition = Assert.Single(factory.GetDefaultDefinitions());
            Assert.Equal("Bandcamp Collection", definition.ImplementationName);
            Assert.IsType<BandcampCollection>(factory.GetInstance(definition));
            Assert.IsType<SkyHookProxy>(container.Resolve<ISearchForNewArtist>());
            Assert.IsType<SkyHookProxy>(container.Resolve<ISearchForNewAlbum>());
            Assert.IsType<SkyHookProxy>(container.Resolve<IProvideArtistInfo>());
        }

        [Fact]
        public void SchemaOffersBandcampCollectionWithIndexerAuthenticationFields()
        {
            var factory = new ImportListFactory(Mock.Of<IImportListStatusService>(), Mock.Of<IImportListRepository>(),
                new IImportList[] { _list }, Mock.Of<IServiceProvider>(), Mock.Of<IEventAggregator>(), _logs.GetCurrentClassLogger());
            var definition = Assert.Single(factory.GetDefaultDefinitions());
            var settings = Assert.IsType<BandcampCollectionSettings>(definition.Settings);

            Assert.Equal("Bandcamp Collection", definition.ImplementationName);
            Assert.Equal(nameof(BandcampCollection), definition.Implementation);
            Assert.Equal(nameof(BandcampCollectionSettings), definition.ConfigContract);
            Assert.Equal(ImportListMonitorType.SpecificAlbum, definition.ShouldMonitor);
            Assert.True(definition.ShouldMonitorExisting);
            Assert.Equal(NewItemMonitorTypes.None, definition.MonitorNewItems);
            Assert.False(definition.EnableAutomaticAdd);

            AssertAuthField(nameof(BandcampCollectionSettings.Cookies), PrivacyLevel.Password);
            AssertAuthField(nameof(BandcampCollectionSettings.AuthConfiguration), PrivacyLevel.Normal);
            Assert.False(settings.Validate().IsValid);
            Assert.True(new BandcampCollectionSettings { AuthConfiguration = "Bandcamp Owner" }.Validate().IsValid);
            Assert.True(new BandcampCollectionSettings { Cookies = "fixture-cookie" }.Validate().IsValid);
        }

        [Fact]
        public void FetchPagesAllPurchasedAlbumsAndDeduplicatesWithoutDownloadLinks()
        {
            UseLocalCookie();
            var requests = ServeCollection(
                """
                {
                  "more_available": true,
                  "last_token": "page-two",
                  "items": [
                    {"item_type":"album", "item_id":10, "band_name":"Harbor Lights", "item_title":"First Light", "token":"album-token"},
                    {"item_type":"track", "item_id":20, "band_name":"Harbor Lights", "item_title":"One Track", "token":"track-token"}
                  ]
                }
                """,
                """
                {
                  "more_available": false,
                  "items": [
                    {"item_type":"album", "item_id":10, "band_name":"Harbor Lights", "item_title":"First Light", "release_date":"2024-02-03T00:00:00Z"},
                    {"item_type":"album", "item_id":20, "band_name":"Harbor Lights", "item_title":"Second Light", "token":"terminal-token"}
                  ]
                }
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights")).Returns([Artist("Harbor Lights", ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("First Light", "Harbor Lights")).Returns([Album("First Light", AlbumId, ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("Second Light", "Harbor Lights")).Returns([Album("Second Light", OtherAlbumId, ArtistId)]);

            var items = _list.Fetch().ToDictionary(x => x.Album);

            Assert.Equal(2, items.Count);
            Assert.Equal("Harbor Lights", items["First Light"].Artist);
            Assert.Equal(new DateTime(2024, 2, 3, 0, 0, 0, DateTimeKind.Utc), items["First Light"].ReleaseDate);
            Assert.Equal(default(DateTime), items["Second Light"].ReleaseDate);
            Assert.Empty(_info.Logs);
            Assert.Equal(2, requests.Count);
            using var firstRequest = JsonDocument.Parse(requests[0].ContentData);
            using var nextRequest = JsonDocument.Parse(requests[1].ContentData);
            Assert.Equal(42L, firstRequest.RootElement.GetProperty("fan_id").GetInt64());
            Assert.Equal("page-two", nextRequest.RootElement.GetProperty("older_than_token").GetString());
        }

        [Fact]
        public void FetchUsesSharedAuthenticationAndKeepsOnlyTheExactNormalizedArtist()
        {
            var settings = Assert.IsType<BandcampCollectionSettings>(_definition.Settings);
            settings.AuthConfiguration = "Bandcamp Owner";
            var provider = new Mock<IBandcampSessionProvider>(MockBehavior.Strict);
            provider.Setup(x => x.GetSessionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new BandcampSession("fixture-owner", 84));
            _sessions.Setup(x => x.GetNamed("Bandcamp Owner")).Returns(provider.Object);
            var request = ServeCollection("""
                {"items":[{"item_id":10,"item_type":"album","band_name":"The H.L. & Friends!","item_title":"First Light"}]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("The H.L. & Friends!")).Returns([
                Artist("HL and Friends Collective", OtherArtistId),
                Artist("hl AND Friends", ArtistId)
            ]);
            _albums.Setup(x => x.SearchForNewAlbum("First Light", "hl AND Friends")).Returns([Album("First Light", AlbumId, ArtistId)]);

            var item = Assert.Single(_list.Fetch());

            Assert.Equal(ArtistId, item.ArtistMusicBrainzId);
            Assert.Empty(_info.Logs);
            using var body = JsonDocument.Parse(Assert.Single(request).ContentData);
            Assert.Equal(84L, body.RootElement.GetProperty("fan_id").GetInt64());
        }

        [Fact]
        public void FetchRejectsAnInexactArtistAndReportsItOnce()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[{"item_id":10,"item_type":"album","band_name":"Harbor Lights","item_title":"First Light"}]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights")).Returns([Artist("Harbor Lights Collective", OtherArtistId)]);

            Assert.Empty(_list.Fetch());

            var report = Assert.Single(_info.Logs);
            Assert.Contains("Harbor Lights / First Light", report);
            Assert.Contains("artist match", report);
        }

        [Fact]
        public void FetchReturnsTheSpecificAlbumAndArtistIdsUsedByLidarr()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[{"item_id":10,"item_type":"album","band_name":"Harbor Lights","item_title":"First Light"}]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights")).Returns([Artist("Harbor Lights", ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("First Light", "Harbor Lights")).Returns([
                Album("Second Light", OtherAlbumId, ArtistId),
                Album("First Light", AlbumId, ArtistId)
            ]);

            var item = Assert.Single(_list.Fetch());

            Assert.Equal(7, item.ImportListId);
            Assert.Equal("Purchases", item.ImportList);
            Assert.Equal("Harbor Lights", item.Artist);
            Assert.Equal(ArtistId, item.ArtistMusicBrainzId);
            Assert.Equal("First Light", item.Album);
            Assert.Equal(AlbumId, item.AlbumMusicBrainzId);
        }

        [Fact]
        public void FetchLogsArtistAndAlbumMissesTogetherWithoutImportingOtherAlbums()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[
                  {"item_id":10,"item_type":"album","band_name":"Harbor Lights","item_title":"First Light"},
                  {"item_id":20,"item_type":"album","band_name":"Distant Signal","item_title":"Static"}
                ]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights")).Returns([Artist("Harbor Lights", ArtistId)]);
            _artists.Setup(x => x.SearchForNewArtist("Distant Signal")).Returns([]);
            _albums.Setup(x => x.SearchForNewAlbum("First Light", "Harbor Lights")).Returns([
                Album("Second Light", AlbumId, ArtistId),
                Album("First Light", OtherAlbumId, OtherArtistId)
            ]);
            _artistInfo.Setup(x => x.GetArtistInfo(ArtistId, 0))
                .Returns(ArtistCatalog("Harbor Lights", ArtistId, new Album { Title = "Second Light", ForeignAlbumId = AlbumId }));

            Assert.Empty(_list.Fetch());

            var report = Assert.Single(_info.Logs);
            Assert.Contains("Harbor Lights / First Light", report);
            Assert.Contains("album match", report);
            Assert.Contains("Distant Signal / Static", report);
            Assert.Contains("artist match", report);
        }

        [Fact]
        public void FetchFindsWobbleGameInMatchedArtistsCatalogAndCachesIt()
        {
            _definition.MetadataProfileId = 5;
            UseLocalCookie();
            ServeCollection("""
                {"items":[
                  {"item_id":10,"item_type":"album","band_name":"Ganja White Night","item_title":"Wobble Game"},
                  {"item_id":20,"item_type":"album","band_name":"Ganja White Night","item_title":"Another Purchase"}
                ]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Ganja White Night")).Returns([Artist("Ganja White Night", ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("Wobble Game", "Ganja White Night")).Returns([]);
            _albums.Setup(x => x.SearchForNewAlbum("Another Purchase", "Ganja White Night")).Returns([]);
            _artistInfo.Setup(x => x.GetArtistInfo(ArtistId, 5)).Returns(ArtistCatalog("Ganja White Night", ArtistId,
                new Album { Title = "Wobble Game", ForeignAlbumId = AlbumId },
                new Album { Title = "ANOTHER  PURCHASE", ForeignAlbumId = OtherAlbumId }));

            var items = _list.Fetch();

            Assert.Equal(2, items.Count);
            Assert.Contains(items, x => x.Album == "Wobble Game" && x.AlbumMusicBrainzId == AlbumId && x.ArtistMusicBrainzId == ArtistId);
            Assert.Contains(items, x => x.AlbumMusicBrainzId == OtherAlbumId);
            Assert.Empty(_info.Logs);
            _artistInfo.Verify(x => x.GetArtistInfo(ArtistId, 5), Times.Once);
        }

        [Fact]
        public void FetchSkipsAmbiguousTitleInMatchedArtistsCatalog()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[{"item_id":10,"item_type":"album","band_name":"Ganja White Night","item_title":"Wobble Game"}]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Ganja White Night")).Returns([Artist("Ganja White Night", ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("Wobble Game", "Ganja White Night")).Returns([]);
            _artistInfo.Setup(x => x.GetArtistInfo(ArtistId, 0)).Returns(ArtistCatalog("Ganja White Night", ArtistId,
                new Album { Title = "Wobble Game", ForeignAlbumId = AlbumId },
                new Album { Title = " WOBBLE  GAME ", ForeignAlbumId = OtherAlbumId }));

            Assert.Empty(_list.Fetch());

            Assert.Contains("Ganja White Night / Wobble Game (no unique exact album match)", Assert.Single(_info.Logs));
        }

        [Fact]
        public void FetchSkipsCatalogFailureAndKeepsOtherPurchases()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[
                  {"item_id":10,"item_type":"album","band_name":"Ganja White Night","item_title":"Wobble Game"},
                  {"item_id":20,"item_type":"album","band_name":"Ganja White Night","item_title":"Another Purchase"},
                  {"item_id":30,"item_type":"album","band_name":"Ganja White Night","item_title":"Matched By Search"}
                ]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Ganja White Night")).Returns([Artist("Ganja White Night", ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("Wobble Game", "Ganja White Night")).Returns([]);
            _albums.Setup(x => x.SearchForNewAlbum("Another Purchase", "Ganja White Night")).Returns([]);
            _albums.Setup(x => x.SearchForNewAlbum("Matched By Search", "Ganja White Night"))
                .Returns([Album("Matched By Search", OtherAlbumId, ArtistId)]);
            _artistInfo.Setup(x => x.GetArtistInfo(ArtistId, 0)).Throws(new SkyHookException("Simulated catalog lookup failure"));

            var item = Assert.Single(_list.Fetch());

            Assert.Equal(OtherAlbumId, item.AlbumMusicBrainzId);
            var report = Assert.Single(_info.Logs);
            Assert.Contains("Ganja White Night / Wobble Game (no unique exact album match)", report);
            Assert.Contains("Ganja White Night / Another Purchase (no unique exact album match)", report);
            _artistInfo.Verify(x => x.GetArtistInfo(ArtistId, 0), Times.Once);
        }

        [Fact]
        public void FetchReturnsOtherPurchasesWhenAnAlbumMetadataSearchFails()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[
                  {"item_id":10,"item_type":"album","band_name":"Harbor Lights","item_title":"First Light"},
                  {"item_id":20,"item_type":"album","band_name":"Harbor Lights","item_title":"Second Light"}
                ]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights")).Returns([Artist("Harbor Lights", ArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("First Light", "Harbor Lights"))
                .Throws(new SkyHookException("Simulated album metadata failure"));
            _albums.Setup(x => x.SearchForNewAlbum("Second Light", "Harbor Lights"))
                .Returns([Album("Second Light", OtherAlbumId, ArtistId)]);

            var item = Assert.Single(_list.Fetch());

            Assert.Equal(OtherAlbumId, item.AlbumMusicBrainzId);
            var report = Assert.Single(_info.Logs);
            Assert.Contains("Harbor Lights / First Light", report);
            Assert.Contains("album metadata search failed", report);
            Assert.DoesNotContain("Second Light", report);
            _artists.Verify(x => x.SearchForNewArtist("Harbor Lights"), Times.Once);
        }

        [Fact]
        public void FetchCachesFailedArtistSearchAndReturnsOtherArtistsPurchases()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[
                  {"item_id":10,"item_type":"album","band_name":"Harbor Lights","item_title":"First Light"},
                  {"item_id":20,"item_type":"album","band_name":"Harbor Lights","item_title":"Second Light"},
                  {"item_id":30,"item_type":"album","band_name":"Distant Signal","item_title":"Static"}
                ]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights"))
                .Throws(new SkyHookException("Simulated artist metadata failure"));
            _artists.Setup(x => x.SearchForNewArtist("Distant Signal")).Returns([Artist("Distant Signal", OtherArtistId)]);
            _albums.Setup(x => x.SearchForNewAlbum("Static", "Distant Signal"))
                .Returns([Album("Static", OtherAlbumId, OtherArtistId)]);

            var item = Assert.Single(_list.Fetch());

            Assert.Equal(OtherAlbumId, item.AlbumMusicBrainzId);
            var report = Assert.Single(_info.Logs);
            Assert.Contains("Harbor Lights / First Light (artist metadata search failed)", report);
            Assert.Contains("Harbor Lights / Second Light (artist metadata search failed)", report);
            _artists.Verify(x => x.SearchForNewArtist("Harbor Lights"), Times.Once);
        }

        [Fact]
        public void FetchPropagatesMetadataSearchCancellation()
        {
            UseLocalCookie();
            ServeCollection("""
                {"items":[{"item_id":10,"item_type":"album","band_name":"Harbor Lights","item_title":"First Light"}]}
                """);
            _artists.Setup(x => x.SearchForNewArtist("Harbor Lights")).Returns([Artist("Harbor Lights", ArtistId)]);
            var cancelledSearch = new SkyHookException("Search cancelled", new OperationCanceledException());
            _albums.Setup(x => x.SearchForNewAlbum("First Light", "Harbor Lights")).Throws(cancelledSearch);

            Assert.Same(cancelledSearch, Assert.Throws<SkyHookException>(() => _list.Fetch()));
            Assert.Empty(_info.Logs);
        }

        [Fact]
        public void FetchRejectsWholeArtistMonitoringEvenIfSavedWithoutTesting()
        {
            _definition.ShouldMonitor = ImportListMonitorType.EntireArtist;

            Assert.Throws<InvalidOperationException>(() => _list.Fetch());
        }

        public void Dispose() => _logs.Dispose();

        private static void AssertAuthField(string field, PrivacyLevel privacy)
        {
            var indexer = typeof(BandcampIndexerSettings).GetProperty(field)!.GetCustomAttribute<FieldDefinitionAttribute>()!;
            var importList = typeof(BandcampCollectionSettings).GetProperty(field)!.GetCustomAttribute<FieldDefinitionAttribute>()!;
            Assert.Equal(indexer.Label, importList.Label);
            Assert.Equal(indexer.Type, importList.Type);
            Assert.Equal(privacy, importList.Privacy);
            Assert.Equal(indexer.Privacy, importList.Privacy);
        }

        private void UseLocalCookie()
        {
            Assert.IsType<BandcampCollectionSettings>(_definition.Settings).Cookies = "fixture-cookie";
            _http.Setup(x => x.ExecuteAsync(It.Is<HttpRequest>(r => r.Method == HttpMethod.Get)))
                .ReturnsAsync((HttpRequest request) => new HttpResponse(request, new HttpHeader(), "var pagedata = {\"fan_id\":42};", HttpStatusCode.OK));
        }

        private List<HttpRequest> ServeCollection(params string[] pages)
        {
            var requests = new List<HttpRequest>();
            var responses = new Queue<string>(pages);
            _http.Setup(x => x.ExecuteAsync(It.Is<HttpRequest>(r => r.Method == HttpMethod.Post)))
                .ReturnsAsync((HttpRequest request) =>
                {
                    requests.Add(request);
                    return new HttpResponse(request, new HttpHeader(), responses.Dequeue(), HttpStatusCode.OK);
                });
            return requests;
        }

        private static Artist Artist(string name, string id) => new() { Name = name, ForeignArtistId = id };

        private static Artist ArtistCatalog(string name, string id, params Album[] albums) =>
            new() { Name = name, ForeignArtistId = id, Albums = albums.ToList() };

        private static Album Album(string title, string id, string artistId) => new()
        {
            Title = title,
            ForeignAlbumId = id,
            ArtistMetadata = new ArtistMetadata { ForeignArtistId = artistId }
        };
    }
}
