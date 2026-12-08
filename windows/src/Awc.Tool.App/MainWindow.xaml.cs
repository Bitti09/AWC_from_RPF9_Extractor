using Awc.WinUI.Common.Services;
using Microsoft.UI.Xaml;

namespace Awc.Tool.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        WindowInterop.ConfigureWindow(this, "AWC-Tool", 1280, 820);
        SetTitleBar(AppTitleBar);
    }
}
