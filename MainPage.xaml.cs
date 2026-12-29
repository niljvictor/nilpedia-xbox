using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace NilpediaXbox
{
    public sealed partial class MainPage : Page
    {
        private const string NilpediaUrl = "https://nilpedia-retrogames.web.app/";
        private const string DesktopUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";

        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private static readonly HashSet<string> DirectDownloadExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".gz", ".tar", ".xz", ".bz2",
            ".iso", ".chd", ".rvz", ".cso", ".pbp", ".bin", ".cue", ".gdi", ".cdi", ".img", ".mdf", ".mds", ".nrg", ".wbfs", ".gcm", ".wia", ".nkit",
            ".nes", ".fds", ".sfc", ".smc", ".gb", ".gbc", ".gba", ".n64", ".z64", ".v64", ".nds", ".3ds", ".cci", ".cia", ".vb",
            ".sms", ".gg", ".md", ".gen", ".smd", ".32x", ".pce", ".sgx", ".ws", ".wsc", ".ngp", ".ngc", ".a26", ".rom",
            ".msix", ".msixbundle", ".appx", ".appxbundle", ".apk", ".vpk", ".pkg", ".nsp", ".xci", ".wad", ".xex", ".xiso",
            ".bps", ".ips", ".xdelta", ".srm", ".sav", ".cfg"
        };

        private static readonly string[] BinaryDownloadMimePrefixes =
        {
            "application/zip",
            "application/x-zip",
            "application/x-7z-compressed",
            "application/x-rar-compressed",
            "application/vnd.rar",
            "application/x-iso9660-image",
            "application/x-compressed",
            "application/x-gzip",
            "application/gzip",
            "application/x-tar",
            "application/msix",
            "application/vns.ms-appx",
            "application/vnd.android.package-archive",
            "application/force-download",
            "application/x-download"
        };

        private CancellationTokenSource _activeDownloadCts;
        private bool _isDialogOpen;
        private bool _isDownloading;
        private string _lastTriggeredDownloadUrl = string.Empty;
        private DateTime _lastTriggeredDownloadUtc = DateTime.MinValue;
        private string _lastKnownPageUrl = NilpediaUrl;

        public MainPage()
        {
            this.InitializeComponent();
            this.Loaded += MainPage_Loaded;
            SystemNavigationManager.GetForCurrentView().BackRequested += MainPage_BackRequested;
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            // Timeout infinito para ROMs grandes (PS2/Wii/GC de vários GB); o cancelamento é controlado por CancellationTokenSource
            var client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DesktopUserAgent);
            return client;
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

                // Disfarça o User-Agent como Edge Desktop para evitar sites bloquearem o Xbox
                try
                {
                    core.Settings.UserAgent = DesktopUserAgent;
                }
                catch
                {
                    // Ignora caso a versão do runtime não permita sobrescrever UserAgent
                }

                core.NavigationStarting += Core_NavigationStarting;
                core.NavigationCompleted += Core_NavigationCompleted;
                core.NewWindowRequested += Core_NewWindowRequested;
                core.DownloadStarting += Core_DownloadStarting;
                core.WebResourceResponseReceived += Core_WebResourceResponseReceived;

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
            if (!IsAllowedWebUri(args.Uri))
            {
                args.Cancel = true;
                return;
            }

            // CAMADA 1: Intercepta links diretos de ROMs/arquivos ANTES do WebView2 tentar baixar (evita o bloqueio do Xbox)
            if (IsDirectDownloadUrl(args.Uri))
            {
                args.Cancel = true;
                SetLoading(false);
                string referer = !string.IsNullOrWhiteSpace(sender.Source) ? sender.Source : _lastKnownPageUrl;
                TriggerCustomDownloadOnUi(args.Uri, ExtractFileNameFromUrl(args.Uri), null, referer);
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
                _lastKnownPageUrl = sender.Source;
            }
        }

        private void Core_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            args.Handled = true;
            if (!IsAllowedWebUri(args.Uri))
            {
                return;
            }

            // CAMADA 2: Se o link target="_blank" já for um arquivo direto, inicia o motor próprio em C# na hora
            if (IsDirectDownloadUrl(args.Uri))
            {
                string referer = !string.IsNullOrWhiteSpace(sender.Source) ? sender.Source : _lastKnownPageUrl;
                TriggerCustomDownloadOnUi(args.Uri, ExtractFileNameFromUrl(args.Uri), null, referer);
                return;
            }

            sender.Navigate(args.Uri);
        }

        private void Core_DownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
        {
            // CAMADA 3: Cancela sempre o gerenciador nativo do Edge (bloqueado no Xbox) e transfere para o motor C# HttpClient
            args.Cancel = true;
            args.Handled = true;

            string downloadUri = args.DownloadOperation?.Uri;
            if (!IsAllowedWebUri(downloadUri))
            {
                return;
            }

            string suggestedName = !string.IsNullOrWhiteSpace(args.ResultFilePath)
                ? Path.GetFileName(args.ResultFilePath)
                : ExtractFileNameFromUrl(downloadUri);

            long? totalBytes = args.DownloadOperation.TotalBytesToReceive;
            string referer = !string.IsNullOrWhiteSpace(sender.Source) ? sender.Source : _lastKnownPageUrl;

            TriggerCustomDownloadOnUi(downloadUri, suggestedName, totalBytes, referer);
        }

        private void Core_WebResourceResponseReceived(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            // CAMADA 4: Captura links dinâmicos sem extensão (ex: download.php?id=123) quando o servidor devolve Content-Disposition: attachment ou MIME binário
            try
            {
                if (args?.Request == null || args.Response == null) return;
                if (!string.Equals(args.Request.Method, "GET", StringComparison.OrdinalIgnoreCase)) return;

                string uri = args.Request.Uri;
                if (!IsAllowedWebUri(uri)) return;
                if (args.Response.StatusCode < 200 || args.Response.StatusCode >= 300) return;

                var headers = args.Response.Headers;
                string contentDisposition = TryGetHeader(headers, "Content-Disposition");
                string contentType = TryGetHeader(headers, "Content-Type");
                string contentLengthRaw = TryGetHeader(headers, "Content-Length");

                long parsedLength;
                long? contentLength = long.TryParse(contentLengthRaw, out parsedLength) && parsedLength > 0
                    ? (long?)parsedLength
                    : null;

                bool isAttachment = !string.IsNullOrEmpty(contentDisposition) &&
                    contentDisposition.IndexOf("attachment", StringComparison.OrdinalIgnoreCase) >= 0;

                bool isBinaryMime = IsBinaryDownloadMime(contentType, contentLength, uri);

                if (!isAttachment && !isBinaryMime)
                {
                    return;
                }

                string fileName = ExtractFileNameFromContentDisposition(contentDisposition);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = ExtractFileNameFromUrl(uri);
                }

                string referer = !string.IsNullOrWhiteSpace(sender.Source) ? sender.Source : _lastKnownPageUrl;

                // Interrompe a navegação do WebView2 para impedir o aviso de erro do Xbox
                try { sender.Stop(); } catch { }

                TriggerCustomDownloadOnUi(uri, fileName, contentLength, referer);
            }
            catch
            {
                // Ignora respostas que não expõem cabeçalhos
            }
        }

        private void TriggerCustomDownloadOnUi(string downloadUrl, string suggestedFileName, long? totalBytes, string refererUrl)
        {
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                await StartCustomDownloadFlowAsync(downloadUrl, suggestedFileName, totalBytes, refererUrl);
            });
        }

        private async Task StartCustomDownloadFlowAsync(string downloadUrl, string suggestedFileName, long? totalBytes, string refererUrl)
        {
            if (!IsAllowedWebUri(downloadUrl))
            {
                return;
            }

            // Evita disparos duplicados quando mais de uma camada detecta o mesmo clique
            DateTime now = DateTime.UtcNow;
            if (string.Equals(_lastTriggeredDownloadUrl, downloadUrl, StringComparison.OrdinalIgnoreCase) &&
                (now - _lastTriggeredDownloadUtc).TotalSeconds < 5.0)
            {
                return;
            }

            if (_isDialogOpen)
            {
                return;
            }

            if (_isDownloading)
            {
                ShowDownloadMessage("⚠ Já existe um download em andamento. Aguarde concluir ou cancele o atual para iniciar outro.", string.Empty, true);
                return;
            }

            _lastTriggeredDownloadUrl = downloadUrl;
            _lastTriggeredDownloadUtc = now;

            string initialName = !string.IsNullOrWhiteSpace(suggestedFileName)
                ? suggestedFileName
                : ExtractFileNameFromUrl(downloadUrl);

            _isDialogOpen = true;
            FolderBrowserDialog picker = null;
            ContentDialogResult result = ContentDialogResult.None;

            try
            {
                picker = new FolderBrowserDialog(initialName, totalBytes);
                result = await picker.ShowAsync();
            }
            catch (Exception ex)
            {
                ShowDownloadMessage($"⚠ Não foi possível abrir o seletor de pastas: {ex.Message}", string.Empty, true);
                return;
            }
            finally
            {
                _isDialogOpen = false;
            }

            if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(picker.SelectedFolderPath))
            {
                return;
            }

            string chosenFolder = picker.SelectedFolderPath;
            StorageFolder chosenStorageFolder = picker.SelectedStorageFolder;
            string chosenFileName = picker.SelectedFileName;
            bool userKeptDefaultName = string.Equals(chosenFileName, FolderBrowserDialog.SanitizeFileName(initialName), StringComparison.OrdinalIgnoreCase);

            await DownloadFileWithHttpClientAsync(
                downloadUrl,
                refererUrl,
                chosenFolder,
                chosenStorageFolder,
                chosenFileName,
                userKeptDefaultName);
        }

        private async Task DownloadFileWithHttpClientAsync(
            string downloadUrl,
            string refererUrl,
            string targetFolderPath,
            StorageFolder targetStorageFolder,
            string targetFileName,
            bool allowServerFilenameOverride)
        {
            _isDownloading = true;
            _activeDownloadCts = new CancellationTokenSource();
            CancellationToken ct = _activeDownloadCts.Token;

            string createdWin32Path = null;
            StorageFile createdStorageFile = null;

            DownloadBar.Visibility = Visibility.Visible;
            BtnCancelDownload.Visibility = Visibility.Visible;
            BtnHideDownloadBar.Visibility = Visibility.Collapsed;
            DownloadProgressBar.IsIndeterminate = true;
            DownloadProgressBar.Value = 0;
            DownloadStatusText.Text = $"Conectando ao servidor para baixar {targetFileName}...";
            DownloadPathText.Text = $"Pasta: {targetFolderPath}";

            try
            {
                string cookieHeader = await BuildCookieHeaderAsync(downloadUrl);

                using (var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", DesktopUserAgent);
                    request.Headers.TryAddWithoutValidation("Accept", "*/*");

                    if (!string.IsNullOrWhiteSpace(cookieHeader))
                    {
                        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    }

                    if (IsAllowedWebUri(refererUrl))
                    {
                        request.Headers.TryAddWithoutValidation("Referer", refererUrl);
                    }

                    // Timeout apenas para a conexão inicial (35s); depois o streaming pode durar o tempo necessário sem cair
                    HttpResponseMessage response;
                    using (var connectTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
                    using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeoutCts.Token))
                    {
                        response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
                    }

                    using (response)
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            throw new Exception($"Servidor recusou o download (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).");
                        }

                        // Evita gravar página HTML (ex: tela de captcha/Cloudflare) como se fosse uma ROM
                        string mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception("O link retornou uma página web (HTML) em vez do arquivo direto. Se houver botão/captcha na página, clique nele até o link final do arquivo.");
                        }

                        // Se o servidor informou o nome real em Content-Disposition e o usuário não renomeou manualmente, aproveita o nome real
                        if (allowServerFilenameOverride)
                        {
                            string serverName = ExtractFileNameFromResponseHeaders(response);
                            if (!string.IsNullOrWhiteSpace(serverName) &&
                                (string.Equals(targetFileName, "download.bin", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(Path.GetExtension(targetFileName))))
                            {
                                targetFileName = FolderBrowserDialog.SanitizeFileName(serverName);
                            }
                        }

                        long? totalBytes = response.Content.Headers.ContentLength;

                        // Abre stream de escrita no USB/SSD (tenta FileStream direto para suportar qualquer extensão no Xbox NTFS, com fallback para StorageFolder)
                        Stream outputStream = null;
                        string displayFinalPath = Path.Combine(targetFolderPath, targetFileName);

                        try
                        {
                            string uniquePath = BuildUniqueFilePath(targetFolderPath, targetFileName);
                            outputStream = new FileStream(uniquePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                            createdWin32Path = uniquePath;
                            displayFinalPath = uniquePath;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            StorageFolder folder = targetStorageFolder ?? await StorageFolder.GetFolderFromPathAsync(targetFolderPath);
                            createdStorageFile = await folder.CreateFileAsync(targetFileName, CreationCollisionOption.GenerateUniqueName);
                            outputStream = await createdStorageFile.OpenStreamForWriteAsync();
                            displayFinalPath = createdStorageFile.Path;
                        }

                        DownloadPathText.Text = $"Destino: {displayFinalPath}";
                        string finalFileName = Path.GetFileName(displayFinalPath);

                        using (outputStream)
                        using (Stream networkStream = await response.Content.ReadAsStreamAsync())
                        {
                            byte[] buffer = new byte[65536];
                            long totalRead = 0;
                            var uiTimer = Stopwatch.StartNew();
                            var speedTimer = Stopwatch.StartNew();

                            while (true)
                            {
                                int read = await networkStream.ReadAsync(buffer, 0, buffer.Length, ct);
                                if (read == 0) break;

                                await outputStream.WriteAsync(buffer, 0, read, ct);
                                totalRead += read;

                                if (uiTimer.ElapsedMilliseconds >= 250)
                                {
                                    uiTimer.Restart();
                                    double elapsedSec = Math.Max(0.1, speedTimer.Elapsed.TotalSeconds);
                                    double bytesPerSec = totalRead / elapsedSec;
                                    string speedText = FormatBytes((long)bytesPerSec) + "/s";

                                    if (totalBytes.HasValue && totalBytes.Value > 0)
                                    {
                                        double pct = Math.Min(100.0, (totalRead * 100.0) / totalBytes.Value);
                                        DownloadProgressBar.IsIndeterminate = false;
                                        DownloadProgressBar.Value = pct;
                                        DownloadStatusText.Text = $"Baixando {finalFileName} — {FormatBytes(totalRead)} / {FormatBytes(totalBytes.Value)} ({pct:0.0}%) • {speedText}";
                                    }
                                    else
                                    {
                                        DownloadProgressBar.IsIndeterminate = true;
                                        DownloadStatusText.Text = $"Baixando {finalFileName} — {FormatBytes(totalRead)} • {speedText}";
                                    }
                                }
                            }

                            await outputStream.FlushAsync(ct);

                            DownloadProgressBar.IsIndeterminate = false;
                            DownloadProgressBar.Value = 100;
                            DownloadStatusText.Text = $"✅ Concluído ({FormatBytes(totalRead)}): {finalFileName}";
                            BtnCancelDownload.Visibility = Visibility.Collapsed;
                            BtnHideDownloadBar.Visibility = Visibility.Visible;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                await CleanupPartialFileAsync(createdWin32Path, createdStorageFile);
                ShowDownloadMessage($"✖ Download cancelado: {targetFileName}", string.Empty, true);
            }
            catch (Exception ex)
            {
                await CleanupPartialFileAsync(createdWin32Path, createdStorageFile);
                ShowDownloadMessage($"⚠ Erro no download: {ex.Message}", $"Link: {downloadUrl}", true);
            }
            finally
            {
                _isDownloading = false;
                if (_activeDownloadCts != null)
                {
                    _activeDownloadCts.Dispose();
                    _activeDownloadCts = null;
                }
            }
        }

        private async Task<string> BuildCookieHeaderAsync(string targetUrl)
        {
            try
            {
                if (Browser?.CoreWebView2?.CookieManager == null) return string.Empty;
                var cookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(targetUrl);
                if (cookies == null || cookies.Count == 0) return string.Empty;
                return string.Join("; ", cookies.Select(c => c.Name + "=" + c.Value));
            }
            catch
            {
                return string.Empty;
            }
        }

        private static async Task CleanupPartialFileAsync(string win32Path, StorageFile storageFile)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(win32Path) && File.Exists(win32Path))
                {
                    File.Delete(win32Path);
                }
            }
            catch
            {
                // Ignora se o arquivo não existir mais
            }

            try
            {
                if (storageFile != null)
                {
                    await storageFile.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
            catch
            {
                // Ignora se já removido
            }
        }

        private void ShowDownloadMessage(string statusText, string pathText, bool allowClose)
        {
            DownloadBar.Visibility = Visibility.Visible;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadStatusText.Text = statusText;
            DownloadPathText.Text = pathText;
            BtnCancelDownload.Visibility = allowClose ? Visibility.Collapsed : Visibility.Visible;
            BtnHideDownloadBar.Visibility = allowClose ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool IsDirectDownloadUrl(string uri)
        {
            Uri parsed;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out parsed)) return false;

            string ext = Path.GetExtension(parsed.AbsolutePath);
            if (!string.IsNullOrEmpty(ext) && DirectDownloadExtensions.Contains(ext))
            {
                return true;
            }

            return false;
        }

        private static bool IsBinaryDownloadMime(string contentType, long? contentLength, string uri)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;

            string mime = contentType.Split(';')[0].Trim().ToLowerInvariant();
            foreach (string prefix in BinaryDownloadMimePrefixes)
            {
                if (mime.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // application/octet-stream só dispara se for arquivo relevante (> 16 KB) ou extensão conhecida
            if (string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                if (IsDirectDownloadUrl(uri)) return true;
                if (contentLength.HasValue && contentLength.Value > 16384) return true;
            }

            return false;
        }

        private static string TryGetHeader(CoreWebView2HttpResponseHeaders headers, string name)
        {
            try
            {
                if (headers != null && headers.Contains(name))
                {
                    return headers.GetHeader(name);
                }
            }
            catch
            {
                // Ignora se cabeçalho indisponível
            }
            return string.Empty;
        }

        private static string ExtractFileNameFromUrl(string uri)
        {
            try
            {
                Uri parsed;
                if (Uri.TryCreate(uri, UriKind.Absolute, out parsed))
                {
                    string raw = Uri.UnescapeDataString(Path.GetFileName(parsed.AbsolutePath));
                    if (!string.IsNullOrWhiteSpace(raw) && raw.Contains("."))
                    {
                        return FolderBrowserDialog.SanitizeFileName(raw);
                    }
                }
            }
            catch
            {
                // Fallback abaixo
            }
            return "download.bin";
        }

        private static string ExtractFileNameFromResponseHeaders(HttpResponseMessage response)
        {
            try
            {
                ContentDispositionHeaderValue cd = response.Content.Headers.ContentDisposition;
                if (cd != null)
                {
                    string candidate = !string.IsNullOrWhiteSpace(cd.FileNameStar) ? cd.FileNameStar : cd.FileName;
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        return candidate.Trim().Trim('"');
                    }
                }

                if (response.RequestMessage?.RequestUri != null)
                {
                    return ExtractFileNameFromUrl(response.RequestMessage.RequestUri.AbsoluteUri);
                }
            }
            catch
            {
                // Ignora erro de parsing
            }
            return string.Empty;
        }

        private static string ExtractFileNameFromContentDisposition(string headerValue)
        {
            if (string.IsNullOrWhiteSpace(headerValue)) return string.Empty;
            try
            {
                ContentDispositionHeaderValue parsed;
                if (ContentDispositionHeaderValue.TryParse(headerValue, out parsed))
                {
                    string candidate = !string.IsNullOrWhiteSpace(parsed.FileNameStar) ? parsed.FileNameStar : parsed.FileName;
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        return candidate.Trim().Trim('"');
                    }
                }
            }
            catch
            {
                // Fallback manual simples
            }
            return string.Empty;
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
            Uri parsed;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out parsed)) return false;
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

        private async void BtnDirectDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_isDialogOpen || _isDownloading)
            {
                return;
            }

            var urlBox = new TextBox
            {
                PlaceholderText = "https://exemplo.com/jogo.zip",
                Text = !string.IsNullOrWhiteSpace(_lastTriggeredDownloadUrl)
                    ? _lastTriggeredDownloadUrl
                    : (Browser?.CoreWebView2?.Source ?? string.Empty),
                Width = 540
            };

            var dialog = new ContentDialog
            {
                Title = "Baixar Link Direto para USB / SSD",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "Cole ou confirme o link direto do arquivo (.zip, .7z, .chd, .iso, .rvz, etc.):",
                            TextWrapping = TextWrapping.Wrap
                        },
                        urlBox
                    }
                },
                PrimaryButtonText = "Escolher Pasta e Baixar",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Primary
            };

            _isDialogOpen = true;
            ContentDialogResult res;
            try
            {
                res = await dialog.ShowAsync();
            }
            finally
            {
                _isDialogOpen = false;
            }

            if (res == ContentDialogResult.Primary)
            {
                string manualUrl = (urlBox.Text ?? string.Empty).Trim();
                if (!IsAllowedWebUri(manualUrl))
                {
                    ShowDownloadMessage("⚠ Link inválido. Informe um endereço começando com http:// ou https://", string.Empty, true);
                    return;
                }

                // Zera deduplicação para permitir re-download manual do mesmo link
                _lastTriggeredDownloadUrl = string.Empty;
                string referer = Browser?.CoreWebView2?.Source ?? _lastKnownPageUrl;
                await StartCustomDownloadFlowAsync(manualUrl, ExtractFileNameFromUrl(manualUrl), null, referer);
            }
        }

        private void BtnCancelDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _activeDownloadCts?.Cancel();
            }
            catch
            {
                // Ignora se já cancelado
            }
        }

        private void BtnHideDownloadBar_Click(object sender, RoutedEventArgs e)
        {
            DownloadBar.Visibility = Visibility.Collapsed;
        }
    }
}
