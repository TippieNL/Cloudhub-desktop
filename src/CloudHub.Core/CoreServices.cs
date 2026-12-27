using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CloudHub.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace CloudHub.Core;

public static class CoreServices
{
    /// <summary>
    /// Everything in this library. The app adds the interfaces of <c>CloudHub.Core.Abstractions</c>,
    /// <see cref="IConflictPrompt"/> and <see cref="IAdminDialogs"/>.
    /// </summary>
    public static IServiceCollection AddCloudHubCore(this IServiceCollection services) => services
        .AddSingleton<IApiService, ApiService>(_ => new ApiService())
        .AddSingleton<ISettingsService, SettingsService>()
        .AddSingleton<IAuthenticationService, AuthenticationService>()
        .AddSingleton<IFileService, FileService>()
        .AddSingleton<IFavoritesService, FavoritesService>()
        .AddSingleton<ISharingService, SharingService>()
        .AddSingleton<ITrashService, TrashService>()
        .AddSingleton<IVersionService, VersionService>()
        .AddSingleton<IStorageService, StorageService>()
        .AddSingleton<IAccountService, AccountService>()
        .AddSingleton<IAdminService, AdminService>()
        .AddSingleton<IRecentService>(s => new RecentService(s.GetRequiredService<Abstractions.AppPaths>(), s.GetRequiredService<IAuthenticationService>()))
        .AddSingleton<IPreviewService, PreviewService>()
        .AddSingleton<PlaybackPositions>()
        .AddSingleton(s => new RetryPolicy(s.GetRequiredService<Abstractions.IConnectivity>()))
        .AddSingleton<IUploadService, UploadService>()
        .AddSingleton<IDownloadService, DownloadService>()
        .AddSingleton<ITransferManager, TransferManager>()
        .AddSingleton<Activity>()
        .AddSingleton<FileActions>()
        .AddSingleton<ShellViewModel>()
        .AddSingleton<SignInViewModel>()
        .AddSingleton<BrowserViewModel>()
        .AddSingleton<HomeViewModel>()
        .AddSingleton<FavoritesViewModel>()
        .AddSingleton<RecentViewModel>()
        .AddSingleton<SharedViewModel>()
        .AddSingleton<TrashViewModel>()
        .AddSingleton<StorageViewModel>()
        .AddSingleton<TransfersViewModel>()
        .AddSingleton<UsersViewModel>()
        .AddSingleton<SecurityViewModel>()
        .AddSingleton<AccountViewModel>()
        .AddSingleton<SettingsViewModel>()
        .AddSingleton<ViewerViewModel>()
        .AddTransient<ShareViewModel>()
        .AddTransient<VersionsViewModel>()
        .AddTransient<FolderPickerViewModel>();
}
