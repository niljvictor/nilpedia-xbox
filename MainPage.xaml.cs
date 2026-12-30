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
        private const string FallbackUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";

        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        // Extensões inequívocas de ROMs, ISOs e arquivos compactados
        private static readonly HashSet<string> DirectDownloadExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".tar", ".xz", ".bz2",
            ".iso", ".chd", ".rvz", ".cso", ".pbp", ".cue", ".gdi", ".cdi", ".mdf", ".mds", ".nrg", ".wbfs", ".gcm", ".wia", ".nkit",
            ".nes", ".fds", ".sfc", ".smc", ".gb", ".gbc", ".gba", ".n64", ".z64", ".v64", ".nds", ".3ds", ".cci", ".cia", ".vb",
            ".sms", ".gen", ".smd", ".32x", ".pce", ".sgx", ".ws", ".wsc", ".ngp", ".ngc", ".a26",
            ".msix", ".msixbundle", ".appx", ".appxbundle", ".apk", ".vpk", ".pkg", ".nsp", ".xci", ".wad", ".xex", ".xiso",
            ".bps", ".ips", ".xdelta"
        };

        // MIME types estritos de arquivo para download
        private static readonly string[] StrictDownloadMimePrefixes =
        {
            "application/zip",
            "application/x-zip",
            "application/x-zip-compressed",
            "application/x-7z-compressed",
            "application/x-rar-compressed",
            "application/vnd.rar",
            "application/x-iso9660-image",
            "application/x-compressed",
            "application/x-tar",
            "application/msix",
            "application/vnd.ms-appx",
            "application/vnd.android.package-archive",
            "application/force-download",
            "application/x-download"
        };

        // MIME types de páginas e sub-recursos web que nunca devem disparar a janela de salvar
        private static readonly string[] IgnoredWebMimePrefixes =
        {
            "text/",
            "image/",
            "font/",
            "audio/",
            "video/",
            "application/javascript",
            "application/x-javascript",
            "application/ecmascript",
            "application/json",
            "application/ld+json",
            "application/xml",
            "application/xhtml",
            "application/wasm",
            "application/pdf",
            "application/x-www-form-urlencoded",
            "application/font-",
            "application/vnd.ms-fontobject",
            "multipart/"
        };

        // Domínios de navegação/busca onde nunca devemos interceptar antes da resposta real do servidor
        private static readonly string[] NonDownloadHosts =
        {
            "nilpedia-retrogames.web.app",
            "google.com",
            "www.google.com",
            "youtube.com",
            "www.youtube.com",
            "m.youtube.com",
            "youtu.be",
            "challenges.cloudflare.com",
            "cloudflare.com",
            "hcaptcha.com",
            "recaptcha.net"
        };

        // Estado de operação atual (download ou extração)
        private CancellationTokenSource _activeOperationCts;
        private bool _isDialogOpen;
        private bool _isBusy;
        private bool _isWebViewInitialized;
        private bool _isWebViewInitializing;
        private bool _showingStartupWarning;
        private Exception _webViewInitException;

        // Estado de navegação e User-Agent real do WebView2 (mantém compatibilidade 100% com Cloudflare/Sec-CH-UA)
        private string _runtimeUserAgent = string.Empty;
        private string _lastTriggeredDownloadUrl = string.Empty;
        private DateTime _lastTriggeredDownloadUtc = DateTime.MinValue;
        private string _lastKnownPageUrl = NilpediaUrl;
        private string _pendingNavigationUri = string.Empty;

        // Estado para botão "Extrair Agora" pós-download
        private string _lastDownloadedArchivePath;
        private string _lastDownloadedFolderPath;
        private StorageFolder _lastDownloadedStorageFolder;

        // Libera temporariamente uma URL de download para abrir a tela do Cloudflare sem loop no modal
        private string _bypassDownloadInterceptUrl = string.Empty;
        private DateTime _bypassDownloadInterceptUntilUtc = DateTime.MinValue;

        // Estado para botão "Tentar Novamente" após verificação Cloudflare
        private PendingRetryInfo _pendingRetry;

        private sealed class PendingRetryInfo
        {
            public string DownloadUrl { get; set; }
            public string RefererUrl { get; set; }
            public string TargetFolderPath { get; set; }
            public StorageFolder TargetStorageFolder { get; set; }
            public string TargetFileName { get; set; }
            public bool AllowServerFilenameOverride { get; set; }
            public bool AutoExtract { get; set; }
            public bool DeleteArchiveAfterExtract { get; set; }
            public bool ExtractIntoSubfolder { get; set; }
        }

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
                AllowAutoRedirect = false, // Redirecionamentos seguidos manualmente com isolamento de cookies por domínio
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = false // Cookies são enviados explicitamente via CookieManager do WebView2 (inclui cf_clearance)
            };

            // Timeout infinito para ROMs grandes (PS2/Wii/GC de vários GB); cancelamento via CancellationTokenSource
            return new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isWebViewInitialized || _isWebViewInitializing)
            {
                return;
            }

            await InitializeWebViewOnceAsync();
        }

        private void Browser_CoreWebView2Initialized(
            Microsoft.UI.Xaml.Controls.WebView2 sender,
            Microsoft.UI.Xaml.Controls.CoreWebView2InitializedEventArgs args)
        {
            if (args?.Exception != null)
            {
                _webViewInitException = args.Exception;
            }

            // Se o CoreWebView2 ficou pronto depois via Browser.Source, anexa os eventos e navega
            if (!_isWebViewInitialized && Browser?.CoreWebView2 != null)
            {
                AttachCoreWebViewEvents(Browser.CoreWebView2);
            }
        }

        private async Task InitializeWebViewOnceAsync()
        {
            if (_isWebViewInitialized || _isWebViewInitializing)
            {
                return;
            }

            _isWebViewInitializing = true;
            _webViewInitException = null;

            try
            {
                SetLoading(true);
                AddressText.Text = "[1/3] Iniciando motor WebView2 no Xbox...";

                Browser.CoreWebView2Initialized -= Browser_CoreWebView2Initialized;
                Browser.CoreWebView2Initialized += Browser_CoreWebView2Initialized;

                // Chama EnsureCoreWebView2Async UMA única vez com timeout de 15s (chamar em loop trava o WinUI 2.8)
                Task initTask = Browser.EnsureCoreWebView2Async().AsTask();
                Task completed = await Task.WhenAny(initTask, Task.Delay(15000));

                if (completed != initTask)
                {
                    // Evita UnobservedTaskException caso initTask falhe após o timeout
                    var _ = initTask.ContinueWith(t => { var ignoredEx = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

                    // Timeout: tenta o fallback oficial via Browser.Source antes de reportar erro
                    AddressText.Text = "[Fallback] Tentando carregar via WebView2.Source...";
                    try
                    {
                        Browser.Source = new Uri(NilpediaUrl);
                    }
                    catch
                    {
                        // Reportado abaixo
                    }

                    await Task.Delay(4000);
                    if (Browser.CoreWebView2 == null)
                    {
                        SetLoading(false);
                        string extraErr = _webViewInitException != null
                            ? $" ({_webViewInitException.Message} | 0x{_webViewInitException.HResult:X8})"
                            : string.Empty;
                        _showingStartupWarning = true;
                        ShowStatusMessage(
                            $"⚠ O motor WebView2 demorou para responder no Xbox{extraErr}. Confirme no Dev Home que App type = App e reinicie o console.",
                            "Dica: aguarde alguns segundos ou clique em 🏠 Nilpédia se não abrir sozinho.",
                            true);
                        return;
                    }

                    // Se Browser.Source já inicializou o CoreWebView2, apenas garante os eventos e NÃO navega uma segunda vez
                    AttachCoreWebViewEvents(Browser.CoreWebView2);
                    return;
                }

                // Propaga eventual exceção lançada pela Task concluída
                await initTask;

                var core = Browser.CoreWebView2;
                if (core == null)
                {
                    string realCause = _webViewInitException != null
                        ? $"{_webViewInitException.Message} (0x{_webViewInitException.HResult:X8})"
                        : "CoreWebView2 retornou nulo sem exceção.";

                    throw new InvalidOperationException(
                        $"{realCause}\n\n" +
                        "No Dev Home do Xbox:\n" +
                        "1. Destaque o Nilpédia, aperte View -> View details -> App type = App (nunca Game).\n" +
                        "2. Reinicie o console (Restart console) antes de abrir o app.");
                }

                AttachCoreWebViewEvents(core);
                AddressText.Text = "[2/3] WebView2 pronto — carregando Nilpédia...";
                core.Navigate(NilpediaUrl);
            }
            catch (Exception ex)
            {
                SetLoading(false);
                AddressText.Text = "Falha ao iniciar o WebView2";
                ShowStatusMessage($"⚠ Erro ao iniciar o WebView2: {ex.Message}", string.Empty, true);
            }
            finally
            {
                _isWebViewInitializing = false;
            }
        }

        private void AttachCoreWebViewEvents(CoreWebView2 core)
        {
            if (core == null || _isWebViewInitialized)
            {
                return;
            }

            var settings = core.Settings;
            if (settings != null)
            {
                TryApplySetting(() => settings.IsStatusBarEnabled = false);
                TryApplySetting(() => settings.AreDefaultContextMenusEnabled = true);
                TryApplySetting(() => settings.AreDevToolsEnabled = false);

                // Mantém o User-Agent nativo do Edge do Xbox para alinhamento com Sec-CH-UA / Cloudflare
                TryApplySetting(() =>
                {
                    if (!string.IsNullOrWhiteSpace(settings.UserAgent))
                    {
                        _runtimeUserAgent = settings.UserAgent;
                    }
                });
            }

            core.NavigationStarting += Core_NavigationStarting;
            core.NavigationCompleted += Core_NavigationCompleted;
            core.NewWindowRequested += Core_NewWindowRequested;
            core.DownloadStarting += Core_DownloadStarting;
            core.WebResourceResponseReceived += Core_WebResourceResponseReceived;
            core.ProcessFailed += Core_ProcessFailed;

            _isWebViewInitialized = true;
        }

        private void Core_ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
        {
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                SetLoading(false);
                if (args != null && args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                {
                    _isWebViewInitialized = false;
                }
                string kindText = args != null ? args.ProcessFailedKind.ToString() : "Desconhecido";
                ShowStatusMessage(
                    $"⚠ O processo do navegador encerrou inesperadamente ({kindText}). Clique em 🏠 Nilpédia ou 🔄 para recarregar.",
                    string.Empty,
                    true);
            });
        }

        private static void TryApplySetting(Action applyAction)
        {
            try
            {
                applyAction();
            }
            catch
            {
                // Ignora configuração não suportada pelo runtime WebView2 do console
            }
        }

        private void MainPage_BackRequested(object sender, BackRequestedEventArgs e)
        {
            try
            {
                if (!_isDialogOpen && Browser?.CoreWebView2 != null && Browser.CoreWebView2.CanGoBack)
                {
                    Browser.CoreWebView2.GoBack();
                    e.Handled = true;
                }
            }
            catch
            {
                _isWebViewInitialized = false;
            }
        }

        private void Core_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            // Permite frames internos about:blank sem cancelar a inicialização do navegador
            if (string.Equals(args.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!IsAllowedWebUri(args.Uri))
            {
                args.Cancel = true;
                return;
            }

            // Nunca interfere em rotas de verificação do Cloudflare / Turnstile / Captcha
            if (IsChallengeOrVerificationUrl(args.Uri))
            {
                _pendingNavigationUri = args.Uri;
                SetLoading(true);
                AddressText.Text = args.Uri;
                return;
            }

            // Se esta URL foi liberada para resolver verificação Cloudflare no navegador, deixa carregar normalmente
            if (IsBypassedForChallenge(args.Uri))
            {
                _pendingNavigationUri = args.Uri;
                SetLoading(true);
                AddressText.Text = args.Uri;
                return;
            }

            // CAMADA 1: Intercepta apenas links diretos inequívocos de ROMs/arquivos compactados
            if (IsDirectDownloadUrl(args.Uri))
            {
                args.Cancel = true;
                SetLoading(false);
                string referer = !string.IsNullOrWhiteSpace(sender?.Source) ? sender.Source : _lastKnownPageUrl;
                TriggerCustomDownloadOnUi(args.Uri, ExtractFileNameFromUrl(args.Uri), null, referer);
                return;
            }

            _pendingNavigationUri = args.Uri;
            SetLoading(true);
            AddressText.Text = args.Uri;
        }

        private async void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            string attemptedUri = !string.IsNullOrWhiteSpace(sender?.Source) ? sender.Source : _pendingNavigationUri;
            _pendingNavigationUri = string.Empty;
            SetLoading(false);
            UpdateNavigationButtons();

            if (!string.IsNullOrWhiteSpace(sender?.Source))
            {
                AddressText.Text = sender.Source;
                _lastKnownPageUrl = sender.Source;
            }

            if (args != null && !args.IsSuccess)
            {
                bool recentDownloadIntercept = (DateTime.UtcNow - _lastTriggeredDownloadUtc).TotalSeconds < 6.0;
                bool isIgnorableCancel = args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled ||
                                         (recentDownloadIntercept && args.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted);

                if (!isIgnorableCancel)
                {
                    ShowStatusMessage(
                        $"⚠ Falha ao carregar a página ({args.WebErrorStatus}). Verifique a internet do Xbox ou clique em 🔄.",
                        attemptedUri ?? NilpediaUrl,
                        true);
                }
                return;
            }

            if (_showingStartupWarning && !_isBusy)
            {
                _showingStartupWarning = false;
                DownloadBar.Visibility = Visibility.Collapsed;
            }

            // Captura uma vez o User-Agent real emitido pelo Chromium do Xbox para usar o mesmo no HttpClient (compatibilidade cf_clearance)
            if (string.IsNullOrWhiteSpace(_runtimeUserAgent) && sender != null)
            {
                await CaptureRuntimeUserAgentAsync(sender);
            }
        }

        private async Task CaptureRuntimeUserAgentAsync(CoreWebView2 core)
        {
            try
            {
                string raw = await core.ExecuteScriptAsync("navigator.userAgent");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    string cleaned = raw.Trim();
                    if (cleaned.Length >= 2 && cleaned.StartsWith("\"") && cleaned.EndsWith("\""))
                    {
                        cleaned = cleaned.Substring(1, cleaned.Length - 2).Replace("\\\"", "\"");
                    }
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        _runtimeUserAgent = cleaned;
                    }
                }
            }
            catch
            {
                // Mantém fallback se falhar
            }
        }

        private string GetEffectiveUserAgent()
        {
            return !string.IsNullOrWhiteSpace(_runtimeUserAgent) ? _runtimeUserAgent : FallbackUserAgent;
        }

        private void Core_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            // Permite que verificações Cloudflare / Turnstile abram popups normalmente se necessário
            if (IsChallengeOrVerificationUrl(args.Uri))
            {
                return;
            }

            args.Handled = true;
            if (!IsAllowedWebUri(args.Uri))
            {
                return;
            }

            // CAMADA 2: Link target="_blank" que já aponta diretamente para uma ROM/arquivo compactado
            if (!IsBypassedForChallenge(args.Uri) && IsDirectDownloadUrl(args.Uri))
            {
                string referer = !string.IsNullOrWhiteSpace(sender?.Source) ? sender.Source : _lastKnownPageUrl;
                TriggerCustomDownloadOnUi(args.Uri, ExtractFileNameFromUrl(args.Uri), null, referer);
                return;
            }

            sender.Navigate(args.Uri);
        }

        private void Core_DownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
        {
            // CAMADA 3 (principal): O Chromium só dispara este evento quando recebe um arquivo real de download
            args.Cancel = true;
            args.Handled = true;

            string downloadUri = args.DownloadOperation?.Uri;
            if (!IsAllowedWebUri(downloadUri) || IsChallengeOrVerificationUrl(downloadUri))
            {
                return;
            }

            string suggestedName = !string.IsNullOrWhiteSpace(args.ResultFilePath)
                ? Path.GetFileName(args.ResultFilePath)
                : ExtractFileNameFromUrl(downloadUri);

            long? totalBytes = args.DownloadOperation?.TotalBytesToReceive;
            string referer = !string.IsNullOrWhiteSpace(sender?.Source) ? sender.Source : _lastKnownPageUrl;

            TriggerCustomDownloadOnUi(downloadUri, suggestedName, totalBytes, referer);
        }

        private void Core_WebResourceResponseReceived(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            // CAMADA 4 (fallback estrito): Só analisa navegações reais (ignora sub-recursos, anúncios e desafios Cloudflare)
            try
            {
                if (args?.Request == null || args.Response == null) return;
                if (!string.Equals(args.Request.Method, "GET", StringComparison.OrdinalIgnoreCase)) return;

                string uri = args.Request.Uri;
                if (!IsAllowedWebUri(uri)) return;
                if (IsChallengeOrVerificationUrl(uri)) return;
                if (args.Response.StatusCode < 200 || args.Response.StatusCode >= 300) return;

                var reqHeaders = args.Request.Headers;
                var respHeaders = args.Response.Headers;

                string cfMitigated = TryGetResponseHeader(respHeaders, "cf-mitigated");
                if (!string.IsNullOrEmpty(cfMitigated))
                {
                    return;
                }

                string secFetchMode = TryGetRequestHeader(reqHeaders, "Sec-Fetch-Mode");
                string secFetchDest = TryGetRequestHeader(reqHeaders, "Sec-Fetch-Dest");
                string acceptHeader = TryGetRequestHeader(reqHeaders, "Accept");

                string contentDisposition = TryGetResponseHeader(respHeaders, "Content-Disposition");
                string contentType = TryGetResponseHeader(respHeaders, "Content-Type");
                string contentLengthRaw = TryGetResponseHeader(respHeaders, "Content-Length");

                bool isAttachment = !string.IsNullOrEmpty(contentDisposition) &&
                    contentDisposition.IndexOf("attachment", StringComparison.OrdinalIgnoreCase) >= 0;

                // FILTRO 1: Bloqueia 100% dos sub-recursos em segundo plano (fetch, XHR, imagens, fontes, JS, CSS, vídeos)
                if (!string.IsNullOrEmpty(secFetchMode))
                {
                    if (!string.Equals(secFetchMode, "navigate", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                else
                {
                    bool looksLikeNavigation = (!string.IsNullOrEmpty(acceptHeader) &&
                                                acceptHeader.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0)
                                               || string.Equals(uri, _pendingNavigationUri, StringComparison.OrdinalIgnoreCase);

                    if (!looksLikeNavigation)
                    {
                        return;
                    }
                }

                if (!string.IsNullOrEmpty(secFetchDest))
                {
                    bool isDocument = string.Equals(secFetchDest, "document", StringComparison.OrdinalIgnoreCase);
                    bool isIframeDownload = string.Equals(secFetchDest, "iframe", StringComparison.OrdinalIgnoreCase) && isAttachment;
                    if (!isDocument && !isIframeDownload)
                    {
                        return;
                    }
                }

                // FILTRO 2: Nunca interrompe HTML, imagens, scripts, JSON, fontes ou mídia normal
                if (IsIgnoredWebMime(contentType))
                {
                    return;
                }

                // FILTRO 3: Só abre o seletor quando há sinal inequívoco de arquivo para download
                string dispositionFileName = ExtractFileNameFromContentDisposition(contentDisposition);
                bool isStrictArchiveMime = IsStrictDownloadMime(contentType);
                bool isOctetStreamFile = IsOctetStreamMime(contentType) &&
                                         (IsDirectDownloadUrl(uri) || !string.IsNullOrWhiteSpace(dispositionFileName));

                if (!isAttachment && !isStrictArchiveMime && !isOctetStreamFile)
                {
                    return;
                }

                long parsedLength;
                long? contentLength = long.TryParse(contentLengthRaw, out parsedLength) && parsedLength > 0
                    ? (long?)parsedLength
                    : null;

                string fileName = !string.IsNullOrWhiteSpace(dispositionFileName)
                    ? dispositionFileName
                    : ExtractFileNameFromUrl(uri);

                string referer = !string.IsNullOrWhiteSpace(sender?.Source) ? sender.Source : _lastKnownPageUrl;

                if (string.Equals(secFetchDest, "document", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(uri, _pendingNavigationUri, StringComparison.OrdinalIgnoreCase))
                {
                    try { sender.Stop(); } catch { }
                }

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

            if (_isBusy)
            {
                ShowStatusMessage("⚠ Já existe um download ou extração em andamento. Aguarde concluir ou cancele o atual.", string.Empty, true);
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
                ShowStatusMessage($"⚠ Não foi possível abrir o seletor de pastas: {ex.Message}", string.Empty, true);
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

            await DownloadAndOptionallyExtractAsync(
                downloadUrl,
                refererUrl,
                chosenFolder,
                chosenStorageFolder,
                chosenFileName,
                userKeptDefaultName,
                picker.AutoExtractAfterDownload,
                picker.DeleteArchiveAfterExtract,
                picker.ExtractIntoSubfolder);
        }

        private async Task DownloadAndOptionallyExtractAsync(
            string downloadUrl,
            string refererUrl,
            string targetFolderPath,
            StorageFolder targetStorageFolder,
            string targetFileName,
            bool allowServerFilenameOverride,
            bool autoExtract,
            bool deleteArchiveAfterExtract,
            bool extractIntoSubfolder)
        {
            _isBusy = true;
            _pendingRetry = null;
            _lastDownloadedArchivePath = null;
            _lastDownloadedFolderPath = null;
            _lastDownloadedStorageFolder = null;

            _activeOperationCts = new CancellationTokenSource();
            CancellationToken ct = _activeOperationCts.Token;

            string createdWin32Path = null;
            StorageFile createdStorageFile = null;
            string finalSavedPath = null;
            bool cloudflareBlocked = false;

            ShowActiveProgressBar($"Conectando ao servidor para baixar {targetFileName}...", $"Pasta: {targetFolderPath}", true);

            try
            {
                string effectiveUa = GetEffectiveUserAgent();
                string resolvedFinalUrl;

                HttpResponseMessage response;
                using (var connectTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeoutCts.Token))
                {
                    response = await SendWithSafeRedirectsAsync(downloadUrl, refererUrl, effectiveUa, linkedCts.Token);
                }

                resolvedFinalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? downloadUrl;

                using (response)
                {
                        bool isCloudflareHeader = IsCloudflareChallengeResponse(response);

                        if (!response.IsSuccessStatusCode)
                        {
                            if (isCloudflareHeader || response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.ServiceUnavailable)
                            {
                                cloudflareBlocked = true;
                                SavePendingRetry(downloadUrl, refererUrl, targetFolderPath, targetStorageFolder, targetFileName, allowServerFilenameOverride, autoExtract, deleteArchiveAfterExtract, extractIntoSubfolder);
                                OpenForCloudflareVerification(resolvedFinalUrl, refererUrl);
                                throw new Exception($"Verificação de segurança (Cloudflare / HTTP {(int)response.StatusCode}). Complete a verificação na página acima e clique em '🔄 Tentar Novamente'.");
                            }

                            throw new Exception($"Servidor recusou o download (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).");
                        }

                        // Evita gravar página HTML/XHTML ou resposta texto curta de erro como se fosse uma ROM
                        string mediaType = (response.Content.Headers.ContentType?.MediaType ?? string.Empty).Trim().ToLowerInvariant();
                        bool isHtmlPage = mediaType == "text/html" || mediaType == "application/xhtml+xml";
                        bool isUnexpectedTextForBinary = mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
                                                         IsBinaryFileExtension(targetFileName);

                        if (isHtmlPage || isUnexpectedTextForBinary)
                        {
                            cloudflareBlocked = true;
                            SavePendingRetry(downloadUrl, refererUrl, targetFolderPath, targetStorageFolder, targetFileName, allowServerFilenameOverride, autoExtract, deleteArchiveAfterExtract, extractIntoSubfolder);
                            OpenForCloudflareVerification(resolvedFinalUrl, refererUrl);
                            throw new Exception("O link retornou uma página web/verificação em vez do arquivo direto. Passe a verificação na tela acima e clique em '🔄 Tentar Novamente'.");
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

                        // Abre stream de escrita no USB/SSD (FileStream direto com fallback para StorageFolder)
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

                        finalSavedPath = displayFinalPath;
                        DownloadPathText.Text = $"Destino: {displayFinalPath}";
                        string finalFileName = Path.GetFileName(displayFinalPath);

                        long totalRead = 0;
                        using (outputStream)
                        using (Stream networkStream = await response.Content.ReadAsStreamAsync())
                        {
                            byte[] buffer = new byte[65536];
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
                        }

                        // Download finalizado com sucesso! Agora decide se extrai automaticamente ou oferece o botão "Extrair Agora"
                        bool isArchive = ArchiveExtractor.IsSupportedArchive(finalSavedPath);

                        if (autoExtract && isArchive)
                        {
                            await RunExtractionWithProgressAsync(
                                finalSavedPath,
                                targetFolderPath,
                                targetStorageFolder,
                                extractIntoSubfolder,
                                deleteArchiveAfterExtract,
                                ct);
                        }
                        else
                        {
                            DownloadProgressBar.IsIndeterminate = false;
                            DownloadProgressBar.Value = 100;
                            DownloadStatusText.Text = $"✅ Download concluído ({FormatBytes(totalRead)}): {finalFileName}";
                            BtnCancelDownload.Visibility = Visibility.Collapsed;
                            BtnHideDownloadBar.Visibility = Visibility.Visible;
                            BtnRetryDownload.Visibility = Visibility.Collapsed;

                            if (isArchive)
                            {
                                _lastDownloadedArchivePath = finalSavedPath;
                                _lastDownloadedFolderPath = targetFolderPath;
                                _lastDownloadedStorageFolder = targetStorageFolder;
                                BtnExtractLast.Visibility = Visibility.Visible;
                            }
                            else
                            {
                                BtnExtractLast.Visibility = Visibility.Collapsed;
                            }
                        }
                }
            }
            catch (OperationCanceledException)
            {
                if (string.IsNullOrEmpty(finalSavedPath))
                {
                    await CleanupPartialFileAsync(createdWin32Path, createdStorageFile);
                    ShowStatusMessage($"✖ Download cancelado: {targetFileName}", string.Empty, true);
                }
                else
                {
                    ShowStatusMessage($"✖ Extração cancelada. O arquivo baixado permanece salvo em: {finalSavedPath}", string.Empty, true);
                    if (ArchiveExtractor.IsSupportedArchive(finalSavedPath))
                    {
                        _lastDownloadedArchivePath = finalSavedPath;
                        _lastDownloadedFolderPath = targetFolderPath;
                        _lastDownloadedStorageFolder = targetStorageFolder;
                        BtnExtractLast.Visibility = Visibility.Visible;
                    }
                }
            }
            catch (Exception ex)
            {
                if (string.IsNullOrEmpty(finalSavedPath))
                {
                    await CleanupPartialFileAsync(createdWin32Path, createdStorageFile);
                }
                ShowStatusMessage($"⚠ {ex.Message}", $"Link: {downloadUrl}", true, showRetry: cloudflareBlocked);
            }
            finally
            {
                _isBusy = false;
                if (_activeOperationCts != null)
                {
                    _activeOperationCts.Dispose();
                    _activeOperationCts = null;
                }
            }
        }

        private async Task RunExtractionWithProgressAsync(
            string archiveFilePath,
            string destinationFolderPath,
            StorageFolder destinationStorageFolder,
            bool createSubfolder,
            bool deleteArchiveAfterSuccess,
            CancellationToken ct)
        {
            string archiveName = Path.GetFileName(archiveFilePath);
            ShowActiveProgressBar($"📦 Extraindo {archiveName}...", $"Destino: {destinationFolderPath}", true);

            var progress = new Progress<ExtractionProgress>(p =>
            {
                DownloadProgressBar.IsIndeterminate = p.TotalBytes <= 0 && p.TotalFiles <= 0;
                DownloadProgressBar.Value = p.Percent;
                DownloadStatusText.Text = $"📦 Extraindo ({p.ExtractedFiles}/{Math.Max(1, p.TotalFiles)}) — {p.Percent:0.0}% • {p.CurrentEntryName}";
                DownloadPathText.Text = $"Extraído: {FormatBytes(p.ExtractedBytes)}" +
                                        (p.TotalBytes > 0 ? $" / {FormatBytes(p.TotalBytes)}" : string.Empty) +
                                        $" → {destinationFolderPath}";
            });

            ExtractionResult res = await ArchiveExtractor.ExtractArchiveAsync(
                archiveFilePath,
                destinationFolderPath,
                destinationStorageFolder,
                createSubfolder,
                deleteArchiveAfterSuccess,
                progress,
                ct);

            string deletedNote = res.SourceArchiveDeleted ? " • Compactado removido" : string.Empty;
            string itemLabel = res.FilesExtracted == 1
                ? res.FirstExtractedFileName
                : $"{res.FilesExtracted} arquivos";

            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 100;
            DownloadStatusText.Text = $"✅ Extraído com sucesso ({FormatBytes(res.BytesExtracted)}): {itemLabel}{deletedNote}";
            DownloadPathText.Text = $"Pasta: {res.DestinationDirectory}";
            BtnCancelDownload.Visibility = Visibility.Collapsed;
            BtnHideDownloadBar.Visibility = Visibility.Visible;
            BtnExtractLast.Visibility = Visibility.Collapsed;
            BtnRetryDownload.Visibility = Visibility.Collapsed;
        }

        private void SavePendingRetry(
            string downloadUrl,
            string refererUrl,
            string targetFolderPath,
            StorageFolder targetStorageFolder,
            string targetFileName,
            bool allowServerFilenameOverride,
            bool autoExtract,
            bool deleteArchiveAfterExtract,
            bool extractIntoSubfolder)
        {
            _pendingRetry = new PendingRetryInfo
            {
                DownloadUrl = downloadUrl,
                RefererUrl = refererUrl,
                TargetFolderPath = targetFolderPath,
                TargetStorageFolder = targetStorageFolder,
                TargetFileName = targetFileName,
                AllowServerFilenameOverride = allowServerFilenameOverride,
                AutoExtract = autoExtract,
                DeleteArchiveAfterExtract = deleteArchiveAfterExtract,
                ExtractIntoSubfolder = extractIntoSubfolder
            };
        }

        private sealed class RedirectCookieEntry
        {
            public string Value { get; set; }
            public string Domain { get; set; }
            public bool SecureOnly { get; set; }
        }

        private async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
            string initialUrl,
            string initialReferer,
            string effectiveUa,
            CancellationToken ct)
        {
            const int maxRedirects = 10;
            string currentUrl = initialUrl;
            string currentReferer = initialReferer;
            var redirectCookies = new List<RedirectCookieEntry>();

            for (int hop = 0; hop <= maxRedirects; hop++)
            {
                if (!IsAllowedWebUri(currentUrl))
                {
                    throw new InvalidOperationException("O servidor redirecionou para um endereço não permitido.");
                }

                string cookieHeader = await BuildCombinedCookieHeaderAsync(currentUrl, currentReferer, redirectCookies);

                using (var request = new HttpRequestMessage(HttpMethod.Get, currentUrl))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", effectiveUa);
                    request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                    request.Headers.TryAddWithoutValidation("Accept-Language", "pt-BR,pt;q=0.9,en-US;q=0.8,en;q=0.7");
                    request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
                    request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                    request.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
                    request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");

                    if (!string.IsNullOrWhiteSpace(cookieHeader))
                    {
                        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    }

                    // Não envia Referer se houver downgrade de HTTPS para HTTP
                    if (IsAllowedWebUri(currentReferer) &&
                        !(currentReferer.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                          currentUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                    {
                        request.Headers.TryAddWithoutValidation("Referer", currentReferer);
                    }

                    HttpResponseMessage response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    int code = (int)response.StatusCode;
                    bool isRedirect = code == 301 || code == 302 || code == 303 || code == 307 || code == 308;

                    if (!isRedirect)
                    {
                        return response;
                    }

                    // Captura Set-Cookie emitido no próprio redirecionamento (ex: token temporário de download), isolado ao host/domínio de origem
                    CaptureRedirectCookies(response, currentUrl, redirectCookies);

                    Uri location = response.Headers.Location;
                    response.Dispose();

                    if (location == null)
                    {
                        throw new InvalidOperationException($"O servidor retornou redirecionamento HTTP {code} sem endereço de destino.");
                    }

                    Uri baseUri = new Uri(currentUrl);
                    Uri nextUri = location.IsAbsoluteUri ? location : new Uri(baseUri, location);

                    if (!IsAllowedWebUri(nextUri.AbsoluteUri))
                    {
                        throw new InvalidOperationException("O redirecionamento do servidor apontou para um protocolo não suportado.");
                    }

                    currentReferer = currentUrl;
                    currentUrl = nextUri.AbsoluteUri;
                }
            }

            throw new InvalidOperationException("Muitos redirecionamentos seguidos ao tentar baixar o arquivo.");
        }

        private static void CaptureRedirectCookies(
            HttpResponseMessage response,
            string responseUrl,
            List<RedirectCookieEntry> jar)
        {
            try
            {
                Uri respUri;
                if (!Uri.TryCreate(responseUrl, UriKind.Absolute, out respUri)) return;

                IEnumerable<string> setCookieValues;
                if (!response.Headers.TryGetValues("Set-Cookie", out setCookieValues)) return;

                foreach (string rawHeader in setCookieValues)
                {
                    if (string.IsNullOrWhiteSpace(rawHeader)) continue;
                    string[] parts = rawHeader.Split(';');
                    if (parts.Length == 0) continue;

                    string nameValue = parts[0].Trim();
                    int eq = nameValue.IndexOf('=');
                    if (eq <= 0) continue;

                    string name = nameValue.Substring(0, eq).Trim();
                    string value = nameValue.Substring(eq + 1).Trim();
                    string domainScope = respUri.Host;
                    bool secureOnly = false;
                    bool isExpired = false;

                    for (int i = 1; i < parts.Length; i++)
                    {
                        string attr = parts[i].Trim();
                        if (string.Equals(attr, "Secure", StringComparison.OrdinalIgnoreCase))
                        {
                            secureOnly = true;
                        }
                        else if (attr.StartsWith("Domain=", StringComparison.OrdinalIgnoreCase))
                        {
                            string rawDomain = attr.Substring(7).Trim().TrimStart('.');
                            // Só aceita Domain se pertencer ao mesmo site registrável da resposta
                            if (!string.IsNullOrWhiteSpace(rawDomain) &&
                                SharesSameSiteDomain(respUri.Host, rawDomain) &&
                                (string.Equals(respUri.Host, rawDomain, StringComparison.OrdinalIgnoreCase) ||
                                 respUri.Host.EndsWith("." + rawDomain, StringComparison.OrdinalIgnoreCase)))
                            {
                                domainScope = rawDomain;
                            }
                        }
                        else if (attr.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase))
                        {
                            int maxAge;
                            if (int.TryParse(attr.Substring(8).Trim(), out maxAge) && maxAge <= 0)
                            {
                                isExpired = true;
                            }
                        }
                        else if (attr.StartsWith("Expires=", StringComparison.OrdinalIgnoreCase))
                        {
                            DateTimeOffset expiresAt;
                            if (DateTimeOffset.TryParse(attr.Substring(8).Trim(), out expiresAt) && expiresAt <= DateTimeOffset.UtcNow)
                            {
                                isExpired = true;
                            }
                        }
                    }

                    string cookieKey = name;
                    jar.RemoveAll(e =>
                        string.Equals(e.Domain, domainScope, StringComparison.OrdinalIgnoreCase) &&
                        e.Value.StartsWith(cookieKey + "=", StringComparison.Ordinal));

                    if (!isExpired)
                    {
                        jar.Add(new RedirectCookieEntry
                        {
                            Domain = domainScope,
                            Value = name + "=" + value,
                            SecureOnly = secureOnly
                        });
                    }
                }
            }
            catch
            {
                // Ignora Set-Cookie malformado
            }
        }

        private bool IsBypassedForChallenge(string uri)
        {
            if (string.IsNullOrWhiteSpace(_bypassDownloadInterceptUrl)) return false;
            if (DateTime.UtcNow > _bypassDownloadInterceptUntilUtc)
            {
                _bypassDownloadInterceptUrl = string.Empty;
                return false;
            }
            return string.Equals(uri, _bypassDownloadInterceptUrl, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBinaryFileExtension(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            string ext = Path.GetExtension(fileName);
            return !string.IsNullOrEmpty(ext) && DirectDownloadExtensions.Contains(ext);
        }

        private void OpenForCloudflareVerification(string preferredUrl, string fallbackUrl)
        {
            try
            {
                string urlToOpen = IsAllowedWebUri(preferredUrl) ? preferredUrl : fallbackUrl;
                if (IsAllowedWebUri(urlToOpen) && Browser?.CoreWebView2 != null)
                {
                    // Libera a URL por 120s na Camada 1 para impedir loop de reabertura do modal ao abrir o desafio Cloudflare
                    _bypassDownloadInterceptUrl = urlToOpen;
                    _bypassDownloadInterceptUntilUtc = DateTime.UtcNow.AddSeconds(120);

                    if (!string.Equals(Browser.CoreWebView2.Source, urlToOpen, StringComparison.OrdinalIgnoreCase))
                    {
                        Browser.CoreWebView2.Navigate(urlToOpen);
                    }
                }
            }
            catch
            {
                // Ignora se WebView2 não estiver disponível
            }
        }

        private static bool IsCloudflareChallengeResponse(HttpResponseMessage response)
        {
            try
            {
                IEnumerable<string> vals;
                if (response.Headers.TryGetValues("cf-mitigated", out vals) &&
                    vals.Any(v => v.IndexOf("challenge", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }

                if (response.Headers.TryGetValues("Server", out vals) &&
                    vals.Any(v => v.IndexOf("cloudflare", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.ServiceUnavailable))
                {
                    return true;
                }
            }
            catch
            {
                // Ignora erro ao ler cabeçalhos
            }
            return false;
        }

        private async Task<string> BuildCombinedCookieHeaderAsync(
            string targetUrl,
            string refererUrl,
            List<RedirectCookieEntry> redirectCookies)
        {
            try
            {
                var cookieMap = new Dictionary<string, string>(StringComparer.Ordinal);
                Uri targetUri;
                bool hasTargetUri = Uri.TryCreate(targetUrl, UriKind.Absolute, out targetUri);

                if (Browser?.CoreWebView2?.CookieManager != null && hasTargetUri)
                {
                    // 1. Cookies da página de origem (ex: cf_clearance gerado na página antes do link final)
                    if (IsAllowedWebUri(refererUrl))
                    {
                        Uri refUri;
                        if (Uri.TryCreate(refererUrl, UriKind.Absolute, out refUri) &&
                            SharesSameSiteDomain(refUri.Host, targetUri.Host))
                        {
                            var refCookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(refererUrl);
                            if (refCookies != null)
                            {
                                foreach (var c in refCookies)
                                {
                                    cookieMap[c.Name] = c.Value;
                                }
                            }
                        }
                    }

                    // 2. Cookies específicos do link de download (têm prioridade sobre referer)
                    var targetCookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(targetUrl);
                    if (targetCookies != null)
                    {
                        foreach (var c in targetCookies)
                        {
                            cookieMap[c.Name] = c.Value;
                        }
                    }
                }

                // 3. Cookies emitidos via Set-Cookie durante saltos 301/302/303/307/308 (restritos ao domínio e Secure)
                if (redirectCookies != null && redirectCookies.Count > 0 && hasTargetUri)
                {
                    bool isHttps = string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                    foreach (var rc in redirectCookies)
                    {
                        if (rc.SecureOnly && !isHttps) continue;
                        bool domainMatches = string.Equals(targetUri.Host, rc.Domain, StringComparison.OrdinalIgnoreCase) ||
                                             targetUri.Host.EndsWith("." + rc.Domain, StringComparison.OrdinalIgnoreCase);
                        if (!domainMatches) continue;

                        int eq = rc.Value.IndexOf('=');
                        if (eq > 0)
                        {
                            string cName = rc.Value.Substring(0, eq);
                            string cVal = rc.Value.Substring(eq + 1);
                            cookieMap[cName] = cVal;
                        }
                    }
                }

                if (cookieMap.Count == 0) return string.Empty;
                return string.Join("; ", cookieMap.Select(kv => kv.Key + "=" + kv.Value));
            }
            catch
            {
                return string.Empty;
            }
        }

        private static readonly HashSet<string> CommonMultiPartPublicSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com.br", "net.br", "org.br", "gov.br", "edu.br", "inf.br",
            "co.uk", "org.uk", "net.uk", "ac.uk", "gov.uk",
            "com.au", "net.au", "org.au", "co.jp", "co.nz", "co.za",
            "com.mx", "com.ar", "com.pt", "co.in", "com.cn"
        };

        private static bool SharesSameSiteDomain(string hostA, string hostB)
        {
            if (string.IsNullOrWhiteSpace(hostA) || string.IsNullOrWhiteSpace(hostB)) return false;
            if (string.Equals(hostA, hostB, StringComparison.OrdinalIgnoreCase)) return true;

            string siteA = GetRegistrableSite(hostA);
            string siteB = GetRegistrableSite(hostB);
            if (string.IsNullOrEmpty(siteA) || string.IsNullOrEmpty(siteB)) return false;

            return string.Equals(siteA, siteB, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetRegistrableSite(string host)
        {
            string[] parts = host.Trim().TrimEnd('.').Split('.');
            if (parts.Length < 2) return string.Empty;

            string lastTwo = parts[parts.Length - 2] + "." + parts[parts.Length - 1];
            if (CommonMultiPartPublicSuffixes.Contains(lastTwo))
            {
                if (parts.Length < 3) return string.Empty;
                return parts[parts.Length - 3] + "." + lastTwo;
            }
            return lastTwo;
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
                // Ignora se já removido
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

        private void ShowActiveProgressBar(string statusText, string pathText, bool indeterminate)
        {
            DownloadBar.Visibility = Visibility.Visible;
            DownloadProgressBar.IsIndeterminate = indeterminate;
            DownloadProgressBar.Value = 0;
            DownloadStatusText.Text = statusText;
            DownloadPathText.Text = pathText;
            BtnCancelDownload.Visibility = Visibility.Visible;
            BtnHideDownloadBar.Visibility = Visibility.Collapsed;
            BtnExtractLast.Visibility = Visibility.Collapsed;
            BtnRetryDownload.Visibility = Visibility.Collapsed;
        }

        private void ShowStatusMessage(string statusText, string pathText, bool allowClose, bool showRetry = false)
        {
            DownloadBar.Visibility = Visibility.Visible;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadStatusText.Text = statusText;
            DownloadPathText.Text = pathText;
            BtnCancelDownload.Visibility = allowClose ? Visibility.Collapsed : Visibility.Visible;
            BtnHideDownloadBar.Visibility = allowClose ? Visibility.Visible : Visibility.Collapsed;
            BtnRetryDownload.Visibility = showRetry && _pendingRetry != null ? Visibility.Visible : Visibility.Collapsed;
            if (showRetry)
            {
                BtnExtractLast.Visibility = Visibility.Collapsed;
            }
        }

        private static bool IsChallengeOrVerificationUrl(string uri)
        {
            if (string.IsNullOrWhiteSpace(uri)) return false;

            if (uri.IndexOf("/cdn-cgi/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uri.IndexOf("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uri.IndexOf("cf-turnstile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uri.IndexOf("__cf_chl", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uri.IndexOf("hcaptcha.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uri.IndexOf("recaptcha", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }

        private static bool IsDirectDownloadUrl(string uri)
        {
            Uri parsed;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out parsed)) return false;

            if (IsChallengeOrVerificationUrl(uri)) return false;

            string host = parsed.Host ?? string.Empty;
            foreach (string ignoredHost in NonDownloadHosts)
            {
                if (string.Equals(host, ignoredHost, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + ignoredHost, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            string path = parsed.AbsolutePath ?? string.Empty;
            if (path.IndexOf("/details/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                path.IndexOf("/blob/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                path.IndexOf("/tree/", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            string ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && DirectDownloadExtensions.Contains(ext))
            {
                return true;
            }

            return false;
        }

        private static bool IsIgnoredWebMime(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;

            string mime = contentType.Split(';')[0].Trim().ToLowerInvariant();
            foreach (string prefix in IgnoredWebMimePrefixes)
            {
                if (mime.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsStrictDownloadMime(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;

            string mime = contentType.Split(';')[0].Trim().ToLowerInvariant();
            foreach (string prefix in StrictDownloadMimePrefixes)
            {
                if (mime.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsOctetStreamMime(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;
            string mime = contentType.Split(';')[0].Trim().ToLowerInvariant();
            return string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase);
        }

        private static string TryGetRequestHeader(CoreWebView2HttpRequestHeaders headers, string name)
        {
            try
            {
                if (headers != null && headers.Contains(name))
                {
                    return headers.GetHeader(name);
                }
            }
            catch { }
            return string.Empty;
        }

        private static string TryGetResponseHeader(CoreWebView2HttpResponseHeaders headers, string name)
        {
            try
            {
                if (headers != null && headers.Contains(name))
                {
                    return headers.GetHeader(name);
                }
            }
            catch { }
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
            catch { }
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
            catch { }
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
            catch { }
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
            try
            {
                if (Browser?.CoreWebView2 == null)
                {
                    BtnBack.IsEnabled = false;
                    BtnForward.IsEnabled = false;
                    return;
                }
                BtnBack.IsEnabled = Browser.CoreWebView2.CanGoBack;
                BtnForward.IsEnabled = Browser.CoreWebView2.CanGoForward;
            }
            catch
            {
                BtnBack.IsEnabled = false;
                BtnForward.IsEnabled = false;
            }
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Browser?.CoreWebView2 != null && Browser.CoreWebView2.CanGoBack)
                {
                    Browser.CoreWebView2.GoBack();
                }
            }
            catch (Exception ex)
            {
                _isWebViewInitialized = false;
                ShowStatusMessage($"⚠ Não foi possível voltar ({ex.Message}). Clique em 🏠 Nilpédia.", string.Empty, true);
            }
        }

        private void BtnForward_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Browser?.CoreWebView2 != null && Browser.CoreWebView2.CanGoForward)
                {
                    Browser.CoreWebView2.GoForward();
                }
            }
            catch (Exception ex)
            {
                _isWebViewInitialized = false;
                ShowStatusMessage($"⚠ Não foi possível avançar ({ex.Message}). Clique em 🏠 Nilpédia.", string.Empty, true);
            }
        }

        private void BtnHome_Click(object sender, RoutedEventArgs e)
        {
            _bypassDownloadInterceptUrl = string.Empty;
            _showingStartupWarning = false;
            try
            {
                if (Browser?.CoreWebView2 != null)
                {
                    AttachCoreWebViewEvents(Browser.CoreWebView2);
                    Browser.CoreWebView2.Navigate(NilpediaUrl);
                }
                else if (Browser != null)
                {
                    AddressText.Text = "Carregando Nilpédia...";
                    Browser.Source = new Uri(NilpediaUrl);
                }
            }
            catch (Exception ex)
            {
                _isWebViewInitialized = false;
                ShowStatusMessage($"⚠ O navegador precisou reiniciar ({ex.Message}). Feche e abra o app se a página não voltar.", string.Empty, true);
            }
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Browser?.CoreWebView2 != null)
                {
                    AttachCoreWebViewEvents(Browser.CoreWebView2);
                    if (string.IsNullOrWhiteSpace(Browser.CoreWebView2.Source) ||
                        string.Equals(Browser.CoreWebView2.Source, "about:blank", StringComparison.OrdinalIgnoreCase))
                    {
                        Browser.CoreWebView2.Navigate(NilpediaUrl);
                    }
                    else
                    {
                        Browser.CoreWebView2.Reload();
                    }
                }
                else if (Browser != null)
                {
                    AddressText.Text = "Carregando Nilpédia...";
                    Browser.Source = new Uri(NilpediaUrl);
                }
            }
            catch (Exception ex)
            {
                _isWebViewInitialized = false;
                ShowStatusMessage($"⚠ Não foi possível recarregar ({ex.Message}). Clique em 🏠 Nilpédia ou reinicie o app.", string.Empty, true);
            }
        }

        private async void BtnDirectDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_isDialogOpen || _isBusy)
            {
                return;
            }

            var urlBox = new TextBox
            {
                PlaceholderText = "https://exemplo.com/jogo.zip",
                Text = !string.IsNullOrWhiteSpace(_lastTriggeredDownloadUrl)
                    ? _lastTriggeredDownloadUrl
                    : (Browser?.CoreWebView2?.Source ?? string.Empty),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 420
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
                            Text = "Cole ou confirme o link direto do arquivo (.zip, .7z, .rar, .chd, .iso, .rvz, etc.):",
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
                    ShowStatusMessage("⚠ Link inválido. Informe um endereço começando com http:// ou https://", string.Empty, true);
                    return;
                }

                _lastTriggeredDownloadUrl = string.Empty;
                string referer = Browser?.CoreWebView2?.Source ?? _lastKnownPageUrl;
                await StartCustomDownloadFlowAsync(manualUrl, ExtractFileNameFromUrl(manualUrl), null, referer);
            }
        }

        // Botão superior "📦 Extrair USB": escolhe qualquer .zip / .rar / .7z já salvo no pendrive/SSD e extrai no console
        private async void BtnExtractUsb_Click(object sender, RoutedEventArgs e)
        {
            if (_isDialogOpen) return;
            if (_isBusy)
            {
                ShowStatusMessage("⚠ Aguarde o download ou extração atual terminar antes de iniciar outra extração.", string.Empty, true);
                return;
            }

            _isDialogOpen = true;
            FolderBrowserDialog picker = null;
            ContentDialogResult result = ContentDialogResult.None;

            try
            {
                picker = new FolderBrowserDialog();
                result = await picker.ShowAsync();
            }
            catch (Exception ex)
            {
                ShowStatusMessage($"⚠ Não foi possível abrir o seletor de arquivos: {ex.Message}", string.Empty, true);
                return;
            }
            finally
            {
                _isDialogOpen = false;
            }

            if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(picker.SelectedArchiveFilePath))
            {
                return;
            }

            await StartStandaloneExtractionAsync(
                picker.SelectedArchiveFilePath,
                picker.SelectedFolderPath,
                picker.SelectedStorageFolder,
                picker.ExtractIntoSubfolder,
                picker.DeleteArchiveAfterExtract);
        }

        // Botão rápido "📦 Extrair Agora" na barra inferior após baixar um .zip/.rar/.7z
        private async void BtnExtractLast_Click(object sender, RoutedEventArgs e)
        {
            if (_isDialogOpen || _isBusy) return;
            bool existsArchive = await CheckArchiveFileExistsAsync(_lastDownloadedArchivePath);
            if (!existsArchive)
            {
                ShowStatusMessage("⚠ O arquivo baixado não foi encontrado para extração.", string.Empty, true);
                BtnExtractLast.Visibility = Visibility.Collapsed;
                return;
            }

            var chkDelete = new CheckBox
            {
                Content = "🗑 Apagar o arquivo compactado após extrair com sucesso",
                IsChecked = false
            };
            var chkSubfolder = new CheckBox
            {
                Content = "📁 Extrair dentro de uma subpasta com o nome do jogo",
                IsChecked = false
            };

            var confirmDlg = new ContentDialog
            {
                Title = "Extrair Arquivo Baixado",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"Arquivo: {Path.GetFileName(_lastDownloadedArchivePath)}\nPasta de destino: {_lastDownloadedFolderPath}",
                            TextWrapping = TextWrapping.Wrap
                        },
                        chkDelete,
                        chkSubfolder
                    }
                },
                PrimaryButtonText = "Extrair Agora",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Primary
            };

            _isDialogOpen = true;
            ContentDialogResult res;
            try
            {
                res = await confirmDlg.ShowAsync();
            }
            finally
            {
                _isDialogOpen = false;
            }

            if (res == ContentDialogResult.Primary)
            {
                await StartStandaloneExtractionAsync(
                    _lastDownloadedArchivePath,
                    _lastDownloadedFolderPath,
                    _lastDownloadedStorageFolder,
                    chkSubfolder.IsChecked == true,
                    chkDelete.IsChecked == true);
            }
        }

        private static async Task<bool> CheckArchiveFileExistsAsync(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            try
            {
                if (File.Exists(filePath)) return true;
            }
            catch
            {
                // Fallback WinRT abaixo (Xbox USB)
            }

            try
            {
                StorageFile sf = await StorageFile.GetFileFromPathAsync(filePath);
                return sf != null;
            }
            catch
            {
                return false;
            }
        }

        private async Task StartStandaloneExtractionAsync(
            string archiveFilePath,
            string destinationFolderPath,
            StorageFolder destinationStorageFolder,
            bool createSubfolder,
            bool deleteArchiveAfterSuccess)
        {
            _isBusy = true;
            _activeOperationCts = new CancellationTokenSource();
            CancellationToken ct = _activeOperationCts.Token;

            try
            {
                await RunExtractionWithProgressAsync(
                    archiveFilePath,
                    destinationFolderPath,
                    destinationStorageFolder,
                    createSubfolder,
                    deleteArchiveAfterSuccess,
                    ct);
            }
            catch (OperationCanceledException)
            {
                ShowStatusMessage($"✖ Extração cancelada: {Path.GetFileName(archiveFilePath)}", string.Empty, true);
            }
            catch (Exception ex)
            {
                ShowStatusMessage($"⚠ Erro ao extrair: {ex.Message}", $"Arquivo: {archiveFilePath}", true);
            }
            finally
            {
                _isBusy = false;
                if (_activeOperationCts != null)
                {
                    _activeOperationCts.Dispose();
                    _activeOperationCts = null;
                }
            }
        }

        // Botão "🔄 Tentar Novamente" após passar pela tela do Cloudflare no navegador
        private async void BtnRetryDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy || _pendingRetry == null) return;

            _bypassDownloadInterceptUrl = string.Empty;
            PendingRetryInfo retry = _pendingRetry;
            string currentReferer = Browser?.CoreWebView2?.Source;
            string effectiveReferer = IsAllowedWebUri(currentReferer) ? currentReferer : retry.RefererUrl;

            await DownloadAndOptionallyExtractAsync(
                retry.DownloadUrl,
                effectiveReferer,
                retry.TargetFolderPath,
                retry.TargetStorageFolder,
                retry.TargetFileName,
                retry.AllowServerFilenameOverride,
                retry.AutoExtract,
                retry.DeleteArchiveAfterExtract,
                retry.ExtractIntoSubfolder);
        }

        private void BtnCancelDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _activeOperationCts?.Cancel();
            }
            catch { }
        }

        private void BtnHideDownloadBar_Click(object sender, RoutedEventArgs e)
        {
            DownloadBar.Visibility = Visibility.Collapsed;
            BtnExtractLast.Visibility = Visibility.Collapsed;
            BtnRetryDownload.Visibility = Visibility.Collapsed;
        }
    }
}
