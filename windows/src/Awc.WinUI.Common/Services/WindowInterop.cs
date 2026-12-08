using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Awc.WinUI.Common.Services;

/// <summary>
/// Helpers for HWND-bound WinUI 3 unpackaged operations (pickers, AppWindow sizing, titlebar).
/// </summary>
public static class WindowInterop
{
    public static nint GetHwnd(Window window) => WindowNative.GetWindowHandle(window);

    public static void ConfigureWindow(Window window, string title, int width, int height)
    {
        window.Title = title;
        window.ExtendsContentIntoTitleBar = true;

        var appWindow = window.AppWindow;
        if (appWindow is not null)
        {
            appWindow.Title = title;
            appWindow.Resize(new SizeInt32(width, height));
        }
    }

    public static FileOpenPicker CreateFileOpenPicker(Window window, params string[] extensions)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.ComputerFolder
        };
        foreach (var ext in extensions)
        {
            picker.FileTypeFilter.Add(ext);
        }

        InitializeWithWindow.Initialize(picker, GetHwnd(window));
        return picker;
    }

    public static FolderPicker CreateFolderPicker(Window window)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.ComputerFolder
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, GetHwnd(window));
        return picker;
    }
}
