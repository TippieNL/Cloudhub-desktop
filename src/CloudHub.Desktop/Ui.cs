using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace CloudHub.Desktop;

/// <summary>Turns what a view model says into what a control shows. Used in bindings, in place of converters.</summary>
public static class Ui
{
    public static Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility Has(string? text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility Both(bool a, bool b) => a && b ? Visibility.Visible : Visibility.Collapsed;
    public static bool IsNot(bool value) => !value;
    public static double Faded(bool cut) => cut ? 0.45 : 1;

    // Icons from Segoe Fluent Icons, which Windows 10 has as Segoe MDL2 Assets.
    public static string Glyph(FileKind kind) => kind switch
    {
        FileKind.Folder => "\uE8D5", FileKind.Image => "\uE91B", FileKind.Video => "\uE714", FileKind.Audio => "\uE8D6", FileKind.Pdf => "\uEA90",
        FileKind.Text => "\uE943", FileKind.Archive => "\uF012", FileKind.Document => "\uE8A5", _ => "\uE7C3",
    };

    /// <summary>The colour of a kind of file, in the theme of the window rather than that of Windows.</summary>
    public static Brush Tint(FileKind kind, ElementTheme theme)
    {
        var name = App.Window is { IsHighContrast: true } ? "HighContrast" : theme == ElementTheme.Light ? "Light" : "Dark";
        foreach (var dictionary in Application.Current.Resources.MergedDictionaries)
            if (dictionary.ThemeDictionaries.TryGetValue(name, out var themed) && themed is ResourceDictionary colours && colours.TryGetValue(kind + "Brush", out var brush)) return (Brush)brush;
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    public static string SortGlyph(SortKey sort, bool descending, string column) => sort.ToString() != column ? "" : descending ? "\uE70D" : "\uE70E";
    public static string FavoriteGlyph(bool favorite) => favorite ? "\uE735" : "\uE734";
    public static string LockGlyph(bool secure) => secure ? "\uE72E" : "\uE785";
    public static string LockText(bool secure) => secure ? "Encrypted connection (https)" : "Not encrypted (http)";

    public static string ServerName(string name, string url) => CloudHub.Core.ViewModels.SignInViewModel.Display(new ServerProfile { Name = name, Url = url });
    public static string ServerDetail(string user, string url) => $"{user} · {url.TrimEnd('/')}";

    public static string TransferGlyph(TransferState state, bool upload) => state switch
    {
        TransferState.Completed => "\uE73E", TransferState.Failed => "\uE783", TransferState.Cancelled => "\uE711",
        TransferState.Paused or TransferState.Held => "\uE769", _ => upload ? "\uE898" : "\uE896",
    };
}
