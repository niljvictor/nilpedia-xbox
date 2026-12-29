using System;
using System.IO;
using Microsoft.Web.WebView2.Core;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace NilpediaXbox
{
    public sealed partial class MainPage : Page
    {
        private const string NilpediaUrl = "https://nilpedia-retrogames.web.app/";

        private CoreWebView2DownloadOperation _activeDownload;
        private bool _isDialogOpen;

        public MainPage()
        {
            this.InitializeComponent();
            this.Loaded += MainPage_Loaded;
            SystemNavigationManager.GetForCurrentView().BackRequested += MainPage_BackRequested;
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                SetLoading(true);
                await Browser.EnsureCoreWebView2Async();

                var core = Browser.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.AreDevToolsEnabled = false;

                core.NavigationStarting += Core_NavigationStarting;
                core.NavigationCompleted += Core_NavigationCompleted;
                core.NewWindowRequested += Core_NewWindowRequested;
                core.DownloadStarting += Core_DownloadStarting;

                core.Navigate(NilpediaUrl);
            }
            catch (Exception ex)
            {
                SetLoading(false);
                var dlg = new ContentDialog
                {
                    Title = "Erro ao iniciar o WebView2",
                    Content = $"Não foi possível inicializar o navegador interno: {ex.Message}",
                    CloseButtonText = "OK"
                };
                await dlg.ShowAsync();
            }
        }

        private void MainPage_BackRequested(object sender, BackRequestedEventArgs e)
        {
            if (!_isDialogOpen && Browser?.CoreWebView2 != null && Browser.CoreWebView2.CanGoBack)
            {
                Browser.CoreWebView2.GoBack();
                e.Handled = true;
            }
        }

        private void Core_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            // Permite apenas esquemas seguros HTTP/HTTPS
            if (!IsAllowedWebUri(args.Uri))
            {
                args.Cancel = true;
                return;
            }

            SetLoading(true);
            AddressText.Text = args.Uri;
        }

        private void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            SetLoading(false);
            UpdateNavigationButtons();
            if (!string.IsNullOrWhiteSpace(sender.Source))
            {
                AddressText.Text = sender.Source;
            }
        }

        private void Core_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            // Links com target="_blank" (Ver Capa, Gameplay, Opções de Download, Cofre) abrem no mesmo app
            args.Handled = true;
            if (IsAllowedWebUri(args.Uri))
            {
                sender.Navigate(args.Uri);
            }
        }

        private async void Core_DownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
        {
            var deferral = args.GetDeferral();
            args.Handled = true; // Oculta o popup minúsculo padrão do Edge

            try
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    try
                    {
                        if (_isDialogOpen)
                        {
                            args.Cancel = true;
                            return;
                        }

                        _isDialogOpen = true;
                        string suggestedName = Path.GetFileName(args.ResultFilePath);
                        long? totalBytes = args.DownloadOperation.TotalBytesToReceive;

                        var picker = new FolderBrowserDialog(suggestedName, totalBytes);
                        var result = await picker.ShowAsync();
                        _isDialogOpen = false;

                        if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(picker.SelectedFolderPath))
                        {
                            args.Cancel = true;
                            return;
                        }

                        string finalPath = BuildUniqueFilePath(picker.SelectedFolderPath, picker.SelectedFileName);
                        args.ResultFilePath = finalPath;

                        AttachDownloadProgress(args.DownloadOperation, finalPath);
                    }
                    catch
                    {
                        _isDialogOpen = false;
                        args.Cancel = true;
                    }
                    finally
                    {
                        deferral.Complete();
                    }
                });
            }
            catch
            {
                args.Cancel = true;
                deferral.Complete();
            }
        }

        private void AttachDownloadProgress(CoreWebView2DownloadOperation operation, string destinationPath)
        {
            _activeDownload = operation;

            DownloadBar.Visibility = Visibility.Visible;
            BtnCancelDownload.Visibility = Visibility.Visible;
            BtnHideDownloadBar.Visibility = Visibility.Collapsed;
            DownloadPathText.Text = $"Destino: {destinationPath}";
            DownloadStatusText.Text = $"Iniciando download: {Path.GetFileName(destinationPath)}";
            DownloadProgressBar.IsIndeterminate = true;
            DownloadProgressBar.Value = 0;

            operation.BytesReceivedChanged += async (s, e) =>
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    long received = Math.Max(0L, s.BytesReceived);
                    long? total = s.TotalBytesToReceive;

                    if (total.HasValue && total.Value > 0)
                    {
                        double pct = Math.Min(100.0, (received * 100.0) / total.Value);
                        DownloadProgressBar.IsIndeterminate = false;
                        DownloadProgressBar.Value = pct;
                        DownloadStatusText.Text = $"Baixando {Path.GetFileName(destinationPath)} — {FormatBytes(received)} / {FormatBytes(total.Value)} ({pct:0.0}%)";
                    }
                    else
                    {
                        DownloadProgressBar.IsIndeterminate = true;
                        DownloadStatusText.Text = $"Baixando {Path.GetFileName(destinationPath)} — {FormatBytes(received)} recebidos";
                    }
                });
            };

            operation.StateChanged += async (s, e) =>
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (s.State == CoreWebView2DownloadState.Completed)
                    {
                        DownloadProgressBar.IsIndeterminate = false;
                        DownloadProgressBar.Value = 100;
                        DownloadStatusText.Text = $"✅ Concluído: {Path.GetFileName(destinationPath)}";
                        BtnCancelDownload.Visibility = Visibility.Collapsed;
                        BtnHideDownloadBar.Visibility = Visibility.Visible;
                        _activeDownload = null;
                    }
                    else if (s.State == CoreWebView2DownloadState.Interrupted)
                    {
                        DownloadProgressBar.IsIndeterminate = false;
                        DownloadStatusText.Text = $"⚠ Download interrompido ({s.InterruptReason}): {Path.GetFileName(destinationPath)}";
                        BtnCancelDownload.Visibility = Visibility.Collapsed;
                        BtnHideDownloadBar.Visibility = Visibility.Visible;
                        _activeDownload = null;
                    }
                });
            };
        }

        private static string BuildUniqueFilePath(string folderPath, string safeFileName)
        {
            string candidate = Path.Combine(folderPath, safeFileName);
            if (!File.Exists(candidate))
            {
                return candidate;
            }

            string baseName = Path.GetFileNameWithoutExtension(safeFileName);
            string ext = Path.GetExtension(safeFileName);

            for (int i = 1; i <= 999; i++)
            {
                string next = Path.Combine(folderPath, $"{baseName} ({i}){ext}");
                if (!File.Exists(next))
                {
                    return next;
                }
            }

            return Path.Combine(folderPath, $"{baseName}_{DateTime.Now:yyyyMMddHHmmss}{ext}");
        }

        private static bool IsAllowedWebUri(string uri)
        {
            if (string.IsNullOrWhiteSpace(uri)) return false;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri parsed)) return false;
            return parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int idx = 0;
            while (size >= 1024 && idx < units.Length - 1)
            {
                size /= 1024;
                idx++;
            }
            return $"{size:0.##} {units[idx]}";
        }

        private void SetLoading(bool loading)
        {
            LoadingRing.IsActive = loading;
            LoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateNavigationButtons()
        {
            if (Browser?.CoreWebView2 == null) return;
            BtnBack.IsEnabled = Browser.CoreWebView2.CanGoBack;
            BtnForward.IsEnabled = Browser.CoreWebView2.CanGoForward;
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (Browser?.CoreWebView2 != null && Browser.CoreWebView2.CanGoBack)
            {
                Browser.CoreWebView2.GoBack();
            }
        }

        private void BtnForward_Click(object sender, RoutedEventArgs e)
        {
            if (Browser?.CoreWebView2 != null && Browser.CoreWebView2.CanGoForward)
            {
                Browser.CoreWebView2.GoForward();
            }
        }

        private void BtnHome_Click(object sender, RoutedEventArgs e)
        {
            Browser?.CoreWebView2?.Navigate(NilpediaUrl);
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e)
        {
            Browser?.CoreWebView2?.Reload();
        }

        private void BtnCancelDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _activeDownload?.Cancel();
            }
            catch
            {
                // Ignora se já finalizado
            }
        }

        private void BtnHideDownloadBar_Click(object sender, RoutedEventArgs e)
        {
            DownloadBar.Visibility = Visibility.Collapsed;
        }
    }
}
