using System.IO;
using System.Net;
using System.Net.Http;
using NewApiManager.Wpf.Infrastructure;
using NewApiManager.Wpf.Models;
using NewApiManager.Wpf.Services;
using NewApiManager.Wpf.ViewModels;

namespace NewApiManager.Verification;

internal static partial class Program
{
    private static void VerifyUpdatePresentation() => VerifyUpdatePresentationAsync().GetAwaiter().GetResult();

    private static async Task VerifyUpdatePresentationAsync()
    {
        var originalSettings = AppPaths.Settings;
        var directory = Path.Combine(Path.GetTempPath(), $"NewApiManager-ViewModel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        MainViewModel? viewModel = null;
        try
        {
            File.WriteAllText(Path.Combine(directory, "new-api.exe"), "test placeholder");
            File.WriteAllText(Path.Combine(directory, "new-api.version"), "v1.0.0-rc.33");
            AppPaths.Configure(new ManagerSettings { NewApiRoot = directory, ServicePort = 18449, GuardianEnabled = false });
            var cachedRelease = new OfficialRelease("v1.0.0-rc.38", "new-api-v1.0.0-rc.38.exe",
                new string('A', 64), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var store = new OfficialReleaseStore(Path.Combine(directory, "release.json"));
            store.Save(cachedRelease);
            var handler = new ViewModelReleaseHandler { Fail = true };
            using var service = new NewApiService();
            var updates = new NewApiUpdateService(service, () => new HttpClient(handler, disposeHandler: false));
            var log = new List<string>();
            viewModel = new MainViewModel(updates, store, _ => { }, log.Add);
            var cachedTime = viewModel.LastCheckText;

            await viewModel.CheckUpdatesOnStartupAsync();
            AssertEqual(UpdateCheckState.Unavailable, viewModel.UpdateState, "A network failure must be neutral.");
            AssertEqual("暂未获取最新信息", viewModel.UpdateStatus, "The query error leaked into the UI.");
            AssertEqual(cachedRelease.TagName, viewModel.LatestVersion, "The cached release was lost.");
            AssertEqual(cachedTime, viewModel.LastCheckText, "A failed query changed the successful check time.");
            AssertTrue(!viewModel.HasError, "A query failure reached the service/install error panel.");
            AssertTrue(viewModel.IsUpdateAvailable, "A cached release should remain installable.");
            AssertTrue(viewModel.InstallButtonText.Contains("上次获取"), "A stale release needs an explicit label.");
            AssertEqual(1, log.Count, "A query failure should be logged once.");
            AssertEqual(cachedRelease, store.Load(), "A failed query overwrote the durable cache.");

            var requestCount = handler.RequestCount;
            await viewModel.CheckUpdatesOnStartupAsync();
            await viewModel.ApplySettingsAsync(AppPaths.Settings);
            await viewModel.CheckUpdatesOnStartupAsync();
            await viewModel.RefreshQuietlyAsync();
            AssertEqual(requestCount, handler.RequestCount, "Settings, local refresh or a second startup hook queried GitHub.");

            handler.Fail = false;
            await viewModel.CheckUpdatesAsync();
            AssertEqual("v1.0.0-rc.39", viewModel.LatestVersion, "A manual refresh did not discover the new release.");
            AssertEqual(UpdateCheckState.Available, viewModel.UpdateState, "A fresh release was not presented.");
            AssertTrue(!viewModel.InstallButtonText.Contains("上次获取"), "A fresh release is still labelled stale.");
            var successfulTime = viewModel.LastCheckText;
            var successfulCache = store.Load();

            handler.FailManifest = true;
            await viewModel.CheckUpdatesAsync();
            AssertEqual(successfulCache, store.Load(), "A partial release query overwrote the complete cache.");
            AssertEqual(successfulTime, viewModel.LastCheckText, "A partial query changed the success time.");
            AssertTrue(!viewModel.HasError, "A missing checksum created a red error.");

            handler.FailManifest = false;
            handler.Pending = new TaskCompletionSource<HttpResponseMessage>();
            var pendingCheck = viewModel.CheckUpdatesAsync();
            requestCount = handler.RequestCount;
            AssertTrue(!viewModel.IsBusy && viewModel.RefreshCommand.CanExecute(null), "The network query blocked service controls.");
            await viewModel.CheckUpdatesAsync();
            AssertEqual(requestCount, handler.RequestCount, "Concurrent update checks were not coalesced.");
            var otherDirectory = Path.Combine(directory, "other");
            Directory.CreateDirectory(otherDirectory);
            File.WriteAllText(Path.Combine(otherDirectory, "new-api.exe"), "test placeholder");
            File.WriteAllText(Path.Combine(otherDirectory, "new-api.version"), "v9.0.0");
            var newSettings = AppPaths.Settings;
            newSettings.NewApiRoot = otherDirectory;
            await viewModel.ApplySettingsAsync(newSettings);
            handler.Pending.SetResult(ViewModelReleaseHandler.Redirect());
            await pendingCheck;
            AssertEqual("v9.0.0", viewModel.CurrentVersion, "An old request overwrote the newly selected directory.");
            AssertEqual(successfulCache, store.Load(), "A cancelled query overwrote the durable cache.");
            AssertTrue(!viewModel.IsUpdateAvailable && !viewModel.HasError, "An obsolete response left an invalid update state.");

            viewModel.Shutdown();
            File.Delete(Path.Combine(directory, "release.json"));
            handler.Pending = null;
            handler.Fail = true;
            viewModel = new MainViewModel(updates, store, _ => { }, _ => { });
            await viewModel.CheckUpdatesOnStartupAsync();
            AssertEqual("尚无更新信息", viewModel.LatestVersion, "A first-time failure fabricated a release.");
            AssertTrue(!viewModel.IsUpdateAvailable && !viewModel.HasError, "A first-time failure should not offer an install or red error.");
        }
        finally
        {
            viewModel?.Shutdown();
            AppPaths.Configure(originalSettings);
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ViewModelReleaseHandler : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public bool FailManifest { get; set; }
        public int RequestCount { get; private set; }
        public TaskCompletionSource<HttpResponseMessage>? Pending { get; set; }

        public static HttpResponseMessage Redirect()
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://github.com/QuantumNous/new-api/releases/tag/v1.0.0-rc.39");
            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (Fail)
            {
                throw new HttpRequestException("Simulated offline connection");
            }
            if (Pending is not null)
            {
                return Pending.Task;
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
            {
                return Task.FromResult(Redirect());
            }
            return Task.FromResult(new HttpResponseMessage(FailManifest ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent($"{new string('B', 64)} *new-api-v1.0.0-rc.39.exe\n")
            });
        }
    }
}
