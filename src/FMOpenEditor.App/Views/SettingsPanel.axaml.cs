using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FMOpenEditor.App.ViewModels;

namespace FMOpenEditor.App.Views;

public partial class SettingsPanel : UserControl
{
    private static readonly FilePickerFileType JsonRecipeFileType = new("JSON edit recipe")
    {
        Patterns = ["*.json"],
        MimeTypes = ["application/json"],
    };

    public SettingsPanel() => InitializeComponent();

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top) return;
        var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose your Football Manager graphics folder",
            AllowMultiple = false,
        });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) vm.GraphicsFolder = path;
    }

    private async void OnExportRecipe(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export edit recipe",
            SuggestedFileName = "edit-recipe.json",
            DefaultExtension = "json",
            FileTypeChoices = [JsonRecipeFileType],
        });
        if (file?.TryGetLocalPath() is { } path) vm.ExportRecipe(path);
    }

    private async void OnImportRecipe(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top) return;
        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import edit recipe",
            AllowMultiple = false,
            FileTypeFilter = [JsonRecipeFileType],
        });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) vm.ImportRecipe(path);
    }
}
