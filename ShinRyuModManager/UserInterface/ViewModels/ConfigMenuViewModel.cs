using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShinRyuModManager.Config;
using ShinRyuModManager.Config.Models;

namespace ShinRyuModManager.UserInterface.ViewModels;

public partial class ConfigMenuViewModel : ViewModelBase
{
    public bool HasUnsavedChanges => ConfigManager.IsDifferentFromCurrent(Draft);
    public Locale[] Locales { get; } = Enum.GetValues<Locale>();
    
    [ObservableProperty]
    private ParlessConfig _draft = ConfigManager.CloneCurrent();
    
    [RelayCommand]
    private void Save()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ConfigManager.Save(Draft);
            
            Draft = ConfigManager.CloneCurrent();
        });
    }
    
    [RelayCommand]
    private void Reset()
    {
        Draft = new ParlessConfig();
    }
    
    [RelayCommand]
    private void Revert()
    {
        Draft = ConfigManager.CloneCurrent();
    }
}
