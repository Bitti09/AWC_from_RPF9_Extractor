using Awc.WinUI.Common.Services;
using Microsoft.UI.Xaml;

namespace Awc.Radio.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        WindowInterop.ConfigureWindow(this, "AWC-Radio", 1280, 820);
        SetTitleBar(AppTitleBar);
    }
}
