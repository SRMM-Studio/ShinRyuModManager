using Avalonia;
using Avalonia.Controls;
using ShinRyuModManager.UserInterface.ViewModels;

namespace ShinRyuModManager.UserInterface.Views;

public partial class ConfigMenuWindow : Window
{
    // How close (in pixels) a header must be to the top to count as "current"
    private const double ActiveThreshold = 48;
    
    private readonly ConfigMenuViewModel _viewModel = new();
    private readonly Control[] _headers;
    
    private bool _syncingNav;
    private bool _forceClose;
    
    public ConfigMenuWindow()
    {
        DataContext = _viewModel;
        
        InitializeComponent();
        
        // Headers must be in order
        _headers =
        [
            ParlessHeader,
            OverridesHeader,
            ModManagerHeader,
            LogsHeader,
            DebugHeader,
        ];
        
        SetNavIndex(0);
    }
    
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        
        if (_forceClose || !_viewModel.HasUnsavedChanges)
            return;
        
        if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
            return;
        
        e.Cancel = true;
        
        var result = await MessageBoxWindow.Show(this, "Unsaved Changes", "You have unsaved changes. Close without saving?", showCancel: true);
        
        if (result == MessageBoxResult.Cancel)
            return;
        
        _forceClose = true;
        
        Close();
    }
    
    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingNav)
            return;
        
        var index = NavList.SelectedIndex;
        
        if (index < 0 || index >= _headers.Length)
            return;
        
        if (_headers[index]?.TranslatePoint(default, SectionsHost) is { } point)
            SettingsScroll.Offset = new Vector(0, point.Y);
    }
    
    private void OnSettingsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var active = 0;
        
        for (var i = 0; i < _headers.Length; i++)
        {
            if (_headers[i].TranslatePoint(default, SettingsScroll) is not { } point)
                continue;
            
            if (point.Y <= ActiveThreshold)
            {
                active = i;
            }
            else
            {
                break;
            }
        }
        
        SetNavIndex(active);
    }
    
    private void SetNavIndex(int index)
    {
        if (NavList.SelectedIndex == index)
            return;
        
        _syncingNav = true;
        
        try
        {
            NavList.SelectedIndex = index;
        }
        finally
        {
            _syncingNav = false;
        }
    }
}

