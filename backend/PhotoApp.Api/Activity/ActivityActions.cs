namespace PhotoApp.Api.Activity;

public static class ActivityActions
{
    public const string AuthRegister = "auth.register";
    public const string AuthLogin = "auth.login";
    public const string AuthMe = "auth.me";
    public const string AuthLogout = "auth.logout";

    public const string AuthExternalLogin = "auth.external_login";
    public const string AuthExternalRegister = "auth.external_register";
    public const string AuthExternalLink = "auth.external_link";
    public const string AuthExternalFailed = "auth.external_failed";

    public const string SubscriptionView = "subscription.view";
    public const string SubscriptionChangeRequest = "subscription.change_request";
    public const string SubscriptionPackageActivated = "subscription.package_activated";

    public const string PhotoGallery = "photo.gallery";
    public const string PhotoSearch = "photo.search";
    public const string PhotoUpload = "photo.upload";
    public const string PhotoEdit = "photo.edit";
    public const string PhotoDelete = "photo.delete";
    public const string PhotoImage = "photo.image";
    public const string PhotoThumbnail = "photo.thumbnail";
    public const string PhotoDownloadOriginal = "photo.download_original";
    public const string PhotoDownloadProcessed = "photo.download_processed";

    public const string AdminUsersList = "admin.users.list";
    public const string AdminUserView = "admin.users.view";
    public const string AdminUserStatistics = "admin.users.statistics";
    public const string AdminUserUpdate = "admin.users.update";
    public const string AdminUserPackageChange = "admin.users.package_change";
    public const string AdminPhotosList = "admin.photos.list";
    public const string AdminPhotoEdit = "admin.photos.edit";
    public const string AdminPhotoDelete = "admin.photos.delete";
    public const string AdminActivitiesList = "admin.activities.list";

    public static readonly IReadOnlySet<string> All = new HashSet<string>
    {
        AuthRegister, AuthLogin, AuthMe, AuthLogout,
        AuthExternalLogin, AuthExternalRegister, AuthExternalLink, AuthExternalFailed,
        SubscriptionView, SubscriptionChangeRequest, SubscriptionPackageActivated,
        PhotoGallery, PhotoSearch, PhotoUpload, PhotoEdit, PhotoDelete,
        PhotoImage, PhotoThumbnail, PhotoDownloadOriginal, PhotoDownloadProcessed,
        AdminUsersList, AdminUserView, AdminUserStatistics, AdminUserUpdate, AdminUserPackageChange,
        AdminPhotosList, AdminPhotoEdit, AdminPhotoDelete, AdminActivitiesList
    };
}

public static class ActorRoles
{
    public const string Anonymous = "Anonymous";
    public const string User = "User";
    public const string Admin = "Admin";

    public const string System = "System";

    public static readonly IReadOnlySet<string> All = new HashSet<string> { Anonymous, User, Admin, System };
}

public static class ActivityTargets
{
    public const string User = "User";
    public const string Photo = "Photo";
}
