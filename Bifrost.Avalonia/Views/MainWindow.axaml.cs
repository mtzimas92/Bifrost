using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bifrost.Avalonia.Themes;
using Bifrost.Avalonia.Views.Dialogs;
using Bifrost.Avalonia.Views.Options;
using Bifrost.Core.ClientManagement;
using Bifrost.Core.Models;
using Bifrost.Core.News;
using Bifrost.Core.SelfUpdate;
using Bifrost.Core.ServerFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bifrost.Avalonia.Views
{
    public partial class MainWindow : Window
    {
        private readonly Dictionary<NewsFeedSourceCategories, IBrush> _newsCategoryBrushes;

        private ClientLauncher _clientLauncher;

        private int _pendingNewsSources = 0;

        public MainWindow()
        {
            InitializeComponent();

            _newsCategoryBrushes = new()
            {
                { NewsFeedSourceCategories.Default,     SolidColorBrush.Parse("#0088cc") },
                { NewsFeedSourceCategories.Server,      SolidColorBrush.Parse("#0f9c23") }
            };

            ThemeManager.Instance.Initialize(AppContext.BaseDirectory);

            if (MainGrid.Background is ImageBrush defaultBackgroundBrush && defaultBackgroundBrush.Source is Bitmap defaultBackground)
                ThemeManager.Instance.AddTheme(new(LauncherTheme.DefaultName, -1, defaultBackground));

            // Clear design news placeholders asap
            if (Design.IsDesignMode == false)
                NewsItemStackPanel.Children.Clear();
        }

        private void Initialize()
        {
            _clientLauncher = new();

            string clientPath = ClientHelper.GetClientPath();
            ClientLauncherInitializationResult result = _clientLauncher.Initialize(clientPath);
            if (result != ClientLauncherInitializationResult.Success)
            {
                Close();
                Environment.Exit(0);
            }

            ApplyTheme(_clientLauncher.GuiConfig.ThemeOverride);
            LoadNews();
            RefreshClientData();
            RefreshServerComboBox();
            _ = UpdateLauncher();
        }

        /// <summary>
        /// Replaces the launcher with a newer release and restarts it. Any failure leaves this version running.
        /// </summary>
        private async Task UpdateLauncher()
        {
            LauncherUpdater updater = LauncherUpdater.ForThisProgram();
            updater.DeleteOldFiles();

            // Just updated: do not look again, so a bad release cannot restart the launcher forever
            if (Environment.GetCommandLineArgs().Contains(LauncherUpdater.UpdatedArgument))
                return;

            LauncherRelease release = await Task.Run(updater.FindUpdate);
            if (release == null || BottomControlsGrid.IsEnabled == false || OwnedWindows.Count > 0)
                return;

            BottomControlsGrid.IsEnabled = false;
            string versionText = VersionTextBlock.Text;

            try
            {
                await Task.Run(() => updater.Install(release, text => Dispatcher.UIThread.Post(() => VersionTextBlock.Text = text)));
                _clientLauncher.SaveData();
                updater.Restart();
                Environment.Exit(0);
            }
            catch (Exception e)
            {
                Dispatcher.UIThread.Post(() => VersionTextBlock.Text = versionText);
                await MessageBoxWindow.Show(this, $"Bifrost {release.Version} could not be installed. You can keep using this version.\n\n{e.Message}", "Launcher Update");
                BottomControlsGrid.IsEnabled = true;
            }
        }

        private void ApplyTheme(string name)
        {
            LauncherTheme theme = ThemeManager.Instance.GetTheme(name);
            if (theme == null)
                return;

            ImageBrush imageBrush = new() { Source = theme.Background };
            MainGrid.Background = imageBrush;
        }

        private void LoadNews()
        {
            if (_clientLauncher.GuiConfig.NewsCategoryFilter == NewsFeedSourceCategories.None)
            {
                NewsGrid.IsVisible = false;
                return;
            }

            NewsGrid.IsVisible = true;

            _clientLauncher.RefreshNewsFeedSources();
            Interlocked.Add(ref _pendingNewsSources, _clientLauncher.NewsFeed.Sources.Count);

            foreach (NewsFeedSource source in _clientLauncher.NewsFeed.Sources.Values)
                Task.Run(() => source.Load(OnNewsFeedSourceLoaded));
        }

        private void OnNewsFeedSourceLoaded(NewsFeedSource source)
        {
            Interlocked.Decrement(ref _pendingNewsSources);

            if (_pendingNewsSources == 0)
                Dispatcher.UIThread.Invoke(RefreshNewsFeed);
        }

        private void RefreshNewsFeed()
        {
            const int MaxNewsFeedItems = 10;

            List<NewsFeedItem> newsList = new();
            _clientLauncher.NewsFeed.GetNews(newsList);

            Controls newsItems = NewsItemStackPanel.Children;
            newsItems.Clear();

            for (int i = 0; i < newsList.Count && i < MaxNewsFeedItems; i++)
            {
                NewsFeedItem newsItem = newsList[i];
                HyperlinkButton button = new() { NavigateUri = new Uri(newsItem.Url) };

                if (_newsCategoryBrushes.TryGetValue(newsItem.Source.Category, out IBrush borderBrush))
                    button.BorderBrush = borderBrush;

                button.Classes.Add("news-item");
                button.Content = new TextBlock() { Text = newsItem.Title };
                newsItems.Add(button);
            }
        }

        private void RefreshClientData()
        {
            VersionTextBlock.Text = $"Game Version: {_clientLauncher.ClientMetadata.Version}";
        }

        private void RefreshServerComboBox()
        {
            ServerComboBox.Items.Clear();
            foreach (ServerInfo serverInfo in _clientLauncher.ServerManager)
            {
                ComboBoxItem serverItem = new() { Content = serverInfo.Name };
                ServerComboBox.Items.Add(serverItem);
            }

            ServerComboBox.SelectedIndex = _clientLauncher.LaunchConfig.ServerIndex;
        }

        /// <summary>
        /// Gets the server's files and checks the DLLs. Returns false if the game must not be started.
        /// </summary>
        private async Task<bool> PrepareServerFiles()
        {
            const string Title = "Server Files";

            string versionText = VersionTextBlock.Text;
            void ShowStatus(string text) => Dispatcher.UIThread.Post(() => VersionTextBlock.Text = text);

            bool installPackage = false;

            while (true)
            {
                bool install = installPackage;
                ServerFilesResult result = await Task.Run(() => _clientLauncher.PrepareServerFiles(ShowStatus, install));
                Dispatcher.UIThread.Post(() => VersionTextBlock.Text = versionText);

                if (result.Success)
                {
                    if (result.NewMods.Count == 0)
                        return true;

                    DialogResult choice = await MessageBoxWindow.Show(this,
                        $"{result.Message}\n\nPress OK to start the game with them. You will not be asked again until a file changes.",
                        Title, MessageBoxType.OKCancel);

                    if (choice != DialogResult.OK)
                        return false;

                    try
                    {
                        await Task.Run(() => _clientLauncher.ConfirmMods(result.NewMods));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Only means the question comes back next time
                    }

                    return true;
                }

                if (result.NeedsInstall)
                {
                    DialogResult choice = await MessageBoxWindow.Show(this, $"{result.Message}\n\nPress OK to install.", Title, MessageBoxType.OKCancel);
                    if (choice != DialogResult.OK)
                        return false;

                    installPackage = true;
                    continue;
                }

                if (result.FilesToSetAside.Count > 0)
                {
                    DialogResult choice = await MessageBoxWindow.Show(this,
                        $"{result.Message}\n\nPress OK to move them out of the game folder. They are kept, not deleted.",
                        Title, MessageBoxType.OKCancel);

                    if (choice != DialogResult.OK)
                        return false;

                    try
                    {
                        string folder = await Task.Run(() => _clientLauncher.SetAsideFiles(result.FilesToSetAside));
                        await MessageBoxWindow.Show(this, $"The files are now in:\n{folder}", Title);
                    }
                    catch (Exception e)
                    {
                        await MessageBoxWindow.Show(this, $"The files could not be moved: {e.Message}", Title);
                        return false;
                    }

                    continue;
                }

                if (result.DownloadPage.Length > 0)
                {
                    DialogResult choice = await MessageBoxWindow.Show(this,
                        $"{result.Message}\n\nPress OK to open the download page:\n{result.DownloadPage}", Title, MessageBoxType.OKCancel);

                    if (choice == DialogResult.OK)
                        await Launcher.LaunchUriAsync(new Uri(result.DownloadPage));

                    return false;
                }

                await MessageBoxWindow.Show(this, result.Message, Title);
                return false;
            }
        }

        #region Event Handlers

        private void Window_Opened(object sender, EventArgs e)
        {
            if (Design.IsDesignMode == false)
                Initialize();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _clientLauncher?.SaveData();
        }

        private async void OptionsButton_Click(object sender, RoutedEventArgs e)
        {
            GuiConfig oldConfig = _clientLauncher.GuiConfig.Clone();

            OptionsWindow optionsWindow = new(_clientLauncher);
            await optionsWindow.ShowDialog(this);

            if (_clientLauncher.GuiConfig.ThemeOverride != oldConfig.ThemeOverride)
                ApplyTheme(_clientLauncher.GuiConfig.ThemeOverride);

            if (_clientLauncher.GuiConfig.NewsCategoryFilter != oldConfig.NewsCategoryFilter ||
                _clientLauncher.GuiConfig.DefaultNewsFeedUrl != oldConfig.DefaultNewsFeedUrl)
            {
                LoadNews();
            }
        }

        private void ServerComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_clientLauncher == null)
                return;

            int selectedIndex = ServerComboBox.SelectedIndex;
            if (selectedIndex == -1)
                return;

            _clientLauncher.LaunchConfig.ServerIndex = selectedIndex;
        }

        private async void ManageServersButton_Click(object sender, RoutedEventArgs e)
        {
            ServerManagementWindow serverManagementWindow = new(_clientLauncher);
            await serverManagementWindow.ShowDialog(this);

            if (serverManagementWindow.ServerListChanged)
            {
                LoadNews();
                RefreshServerComboBox();
            }
        }

        private async void PlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (Design.IsDesignMode)
                return;

            BottomControlsGrid.IsEnabled = false;

            // Update the game files for the selected server first. A failed update never blocks playing.
            string versionText = VersionTextBlock.Text;
            VersionTextBlock.Text = "Checking for game updates...";
            var update = await Task.Run(_clientLauncher.UpdateGameFiles);
            VersionTextBlock.Text = versionText;

            if (update.Success == false)
            {
                DialogResult choice = await MessageBoxWindow.Show(this, $"{update.Message}\n\nPress OK to play anyway.",
                    "Game Update", MessageBoxType.OKCancel);

                if (choice != DialogResult.OK)
                {
                    BottomControlsGrid.IsEnabled = true;
                    return;
                }
            }

            if (await PrepareServerFiles() == false)
            {
                BottomControlsGrid.IsEnabled = true;
                return;
            }

            // Do the launch asynchronously because it may be delayed by an antivirus check.
            if (await Task.Run(_clientLauncher.Launch))
            {
                Close();
            }
            else
            {
                await MessageBoxWindow.Show(this, "Failed to launch game client.", "Error");
                BottomControlsGrid.IsEnabled = true;
            }
        }

        #endregion
    }
}