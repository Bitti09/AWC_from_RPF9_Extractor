using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Awc.UI.Common.Services;

/// <summary>
/// Cross-platform Avalonia <see cref="IStorageProvider"/> file/folder picker helpers.
/// Replaces all Windows-only Win32/Tkinter file dialogs.
/// </summary>
public static class StorageDialogService
{
    public static async Task<string?> PickFolderAsync(Window owner, string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public static async Task<IReadOnlyList<string>> PickFilesAsync(
        Window owner,
        string title,
        bool allowMultiple,
        params (string Name, string[] Patterns)[] filters)
    {
        var types = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList();
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            FileTypeFilter = types,
        });

        var result = new List<string>(files.Count);
        foreach (var f in files)
        {
            string? local = f.TryGetLocalPath();
            if (!string.IsNullOrEmpty(local))
            {
                result.Add(local);
            }
        }
        return result;
    }

    public static async Task<string?> PickSaveFileAsync(
        Window owner,
        string title,
        string suggestedFileName,
        string defaultExtension,
        params (string Name, string[] Patterns)[] filters)
    {
        var types = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList();
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            FileTypeChoices = types,
        });
        return file?.TryGetLocalPath();
    }
}
