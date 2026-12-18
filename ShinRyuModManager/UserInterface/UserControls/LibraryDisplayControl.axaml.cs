using Avalonia.Controls;
using Avalonia.Interactivity;
using Serilog;
using ShinRyuModManager.UserInterface.ViewModels;
using ShinRyuModManager.UserInterface.Views;
using Utils;

namespace ShinRyuModManager.UserInterface.UserControls;

public partial class LibraryDisplayControl : UserControl
{
    private readonly LibMeta _meta;
    private readonly LibraryDisplayControlViewModel _viewModel;

    private LibMeta _localMeta;
    private bool _isLibraryInstalled;
    private bool _isLibraryEnabled;
    private bool _isLibraryUpdateAvailable;

    // ReSharper disable once MemberCanBePrivate.Global
    public LibraryDisplayControl()
    {
        InitializeComponent();
    }

    public LibraryDisplayControl(LibMeta meta) : this()
    {
        _viewModel = new LibraryDisplayControlViewModel(meta);
        DataContext = _viewModel;

        _meta = meta;

        RefreshComponent();
    }

    private void RefreshComponent()
    {
        CompareToLocalInstallation();
        UpdateButtonVisibility();
    }

    private void CompareToLocalInstallation()
    {
        var dirPath = Path.Combine(GamePath.LIBRARIES, _meta.GUID.ToString());
        var metaPath = Path.Combine(dirPath, Constants.LIBRARIES_LIBMETA_FILE_NAME);

        if (Directory.Exists(dirPath))
        {
            _isLibraryInstalled = true;
            _isLibraryEnabled = false;

            if (!File.Exists(metaPath))
            {
                _isLibraryInstalled = false;
                return;
            }

            var yamlString = File.ReadAllText(metaPath);

            _localMeta = LibMeta.ReadLibMeta(yamlString);
            _isLibraryEnabled = !File.Exists(Path.Combine(GamePath.LibrariesPath, _meta.GUID.ToString(), ".disabled"));
            _isLibraryUpdateAvailable = Utils.CompareVersionIsHigher(_meta.Version, _localMeta.Version);

            if (_isLibraryUpdateAvailable)
                _viewModel.Version = $"{_meta.Version} (Installed: {_localMeta.Version})";
        }
        else if (_meta.IsLocal)
        {
            _isLibraryInstalled = true;
            _isLibraryEnabled = true;
        }
        else
        {
            _isLibraryInstalled = false;
        }
    }

    private void UpdateButtonVisibility()
    {
        _viewModel.EnableBtnVisibility = false;
        _viewModel.DisableBtnVisibility = false;
        _viewModel.InstallBtnVisibility = false;
        _viewModel.UninstallBtnVisibility = false;
        _viewModel.UpdateBtnVisibility = false;
        _viewModel.SourceBtnVisibility = false;

        if (_isLibraryInstalled)
        {
            if (!_meta.IsLocal)
            {
                _viewModel.UninstallBtnVisibility = true;
            }

            if (_isLibraryUpdateAvailable)
            {
                _viewModel.UpdateBtnVisibility = true;
            }

            if (_isLibraryEnabled)
            {
                if (_meta.CanBeDisabled)
                    _viewModel.DisableBtnVisibility = true;
            }
            else
            {
                _viewModel.EnableBtnVisibility = true;
            }
        }
        else
        {
            _viewModel.InstallBtnVisibility = true;
        }

        if (!_meta.IsLocal && !string.IsNullOrEmpty(_meta.Source) && _meta.Source.StartsWith("http"))
        {
            _viewModel.SourceBtnVisibility = true;
            _viewModel.SourceLink = _meta.Source;
        }
    }

    private async void InstallOrUpdate_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_meta.IsLocal)
                return;

            await Program.InstallLibraryAsync(_meta.GUID.ToString());

            RefreshComponent();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Failed to install library!");

            var window = TopLevel.GetTopLevel(this) as Window;
            await MessageBoxWindow.Show(window, "Fatal", "An error has occurred.\nPlease check\"srmm_errors.txt\" for more info.");
        }
    }

    private async void Uninstall_OnClick(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(GamePath.LIBRARIES, _meta.GUID.ToString());

        if (!Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, true);
        }
        catch
        {
            await MessageBoxWindow.Show((Window)TopLevel.GetTopLevel(this), "Error", "Unable to delete the library folder, folder might still be in use.");
        }

        RefreshComponent();
    }

    private void Enable_OnClick(object sender, RoutedEventArgs e)
    {
        _isLibraryEnabled = true;

        // Delete invisible file
        var flagFilePath = Path.Combine(GamePath.LibrariesPath, _meta.GUID.ToString(), ".disabled");

        if (File.Exists(flagFilePath))
            File.Delete(flagFilePath);

        UpdateButtonVisibility();
    }

    private void Disable_OnClick(object sender, RoutedEventArgs e)
    {
        _isLibraryEnabled = false;

        // Write invisible file as flag for Parless
        var flagFilePath = Path.Combine(GamePath.LibrariesPath, _meta.GUID.ToString(), ".disabled");
        File.Create(flagFilePath).Close();
        File.SetAttributes(flagFilePath, File.GetAttributes(flagFilePath) | FileAttributes.Hidden);

        UpdateButtonVisibility();
    }
}
