using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace NilpediaXbox
{
    public enum FolderDialogMode
    {
        DownloadDestination,
        SelectArchiveToExtract
    }

    public sealed class BrowserListItem
    {
        public string Name { get; set; }
        public string FullPath { get; set; }
        public bool IsDirectory { get; set; }
        public string DisplayText { get; set; }
        public string SubText { get; set; }

        public override string ToString()
        {
            return DisplayText ?? Name ?? string.Empty;
        }
    }

    public sealed partial class FolderBrowserDialog : ContentDialog
    {
        private const string LastFolderSettingKey = "Nilpedia_LastDownloadFolder";

        public FolderDialogMode DialogMode { get; }
        public string SelectedFolderPath { get; private set; }
        public StorageFolder SelectedStorageFolder { get; private set; }
        public string SelectedFileName { get; private set; }
        public string SelectedArchiveFilePath { get; private set; }

        public bool AutoExtractAfterDownload { get; private set; }
        public bool DeleteArchiveAfterExtract { get; private set; }
        public bool ExtractIntoSubfolder { get; private set; }

        private string _currentPath = string.Empty;
        private StorageFolder _currentStorageFolder;
        private string _lastSavedFolder = string.Empty;
        private readonly Dictionary<string, StorageFolder> _knownDriveFolders = new Dictionary<string, StorageFolder>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> HiddenSystemFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System Volume Information",
            "$RECYCLE.BIN",
            "Recovery",
            "Config.Msi"
        };

        // Construtor 1: Escolher pasta de destino para download (com opções de extração para .zip/.rar/.7z)
        public FolderBrowserDialog(string suggestedFileName, long? totalBytes)
        {
            this.InitializeComponent();
            DialogMode = FolderDialogMode.DownloadDestination;

            string safeName = SanitizeFileName(suggestedFileName);
            FileNameBox.Text = safeName;

            string sizeLabel = totalBytes.HasValue && totalBytes.Value > 0
                ? $" ({FormatBytes(totalBytes.Value)})"
                : string.Empty;

            this.Title = "Escolher Pasta de Destino (USB / SSD)";
            this.PrimaryButtonText = "Salvar Nesta Pasta";
            FileInfoText.Text = $"Escolha a pasta no USB/SSD para salvar{sizeLabel}:";

            FileNamePanel.Visibility = Visibility.Visible;
            SelectedArchivePanel.Visibility = Visibility.Collapsed;
            UpdateArchiveOptionsVisibility(safeName);

            this.Loaded += FolderBrowserDialog_Loaded;
        }

        // Construtor 2: Navegar no USB/SSD e escolher um arquivo .zip/.rar/.7z já salvo para extrair
        public FolderBrowserDialog()
        {
            this.InitializeComponent();
            DialogMode = FolderDialogMode.SelectArchiveToExtract;

            this.Title = "Extrair Arquivo Compactado no USB / SSD";
            this.PrimaryButtonText = "Extrair Arquivo";
            FileInfoText.Text = "Navegue pelas pastas do USB/SSD e clique em um arquivo .zip, .rar ou .7z para extrair:";

            FileNamePanel.Visibility = Visibility.Collapsed;
            BtnNewFolder.Visibility = Visibility.Collapsed;
            SelectedArchivePanel.Visibility = Visibility.Visible;
            ExtractOptionsPanel.Visibility = Visibility.Visible;

            ChkAutoExtract.Visibility = Visibility.Collapsed;
            ExtractHintText.Text = "Os arquivos serão extraídos na mesma pasta onde o compactado está salvo (ou em uma subpasta se marcar abaixo).";
            ChkDeleteArchive.IsEnabled = true;
            ChkCreateSubfolder.IsEnabled = true;
            ChkDeleteArchive.Margin = new Thickness(0);
            ChkCreateSubfolder.Margin = new Thickness(0);

            this.Loaded += FolderBrowserDialog_Loaded;
        }

        private async void FolderBrowserDialog_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadAvailableDrivesAsync();
        }

        private void FileNameBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (DialogMode == FolderDialogMode.DownloadDestination)
            {
                UpdateArchiveOptionsVisibility(FileNameBox.Text);
            }
        }

        private void UpdateArchiveOptionsVisibility(string fileName)
        {
            bool isArchive = ArchiveExtractor.IsSupportedArchive(fileName);
            ExtractOptionsPanel.Visibility = isArchive ? Visibility.Visible : Visibility.Collapsed;
            if (!isArchive)
            {
                ChkAutoExtract.IsChecked = false;
                ChkDeleteArchive.IsChecked = false;
                ChkCreateSubfolder.IsChecked = false;
            }
        }

        private void ChkAutoExtract_Changed(object sender, RoutedEventArgs e)
        {
            bool enabled = ChkAutoExtract.IsChecked == true;
            ChkDeleteArchive.IsEnabled = enabled;
            ChkCreateSubfolder.IsEnabled = enabled;
            if (!enabled)
            {
                ChkDeleteArchive.IsChecked = false;
                ChkCreateSubfolder.IsChecked = false;
            }
        }

        private async Task LoadAvailableDrivesAsync()
        {
            DrivesPanel.Children.Clear();
            _knownDriveFolders.Clear();
            var detectedPaths = new List<string>();

            // 1. Detecta unidades removíveis via API UWP oficial (Xbox Dev Mode)
            try
            {
                var removable = await KnownFolders.RemovableDevices.GetFoldersAsync();
                foreach (var folder in removable)
                {
                    if (!string.IsNullOrWhiteSpace(folder.Path))
                    {
                        string normalized = NormalizePath(folder.Path);
                        AddUniquePath(detectedPaths, normalized);
                        _knownDriveFolders[normalized] = folder;
                    }
                }
            }
            catch
            {
                // Continua com detecção por letra de unidade
            }

            // 2. Verifica letras comuns de USB/SSD no Xbox e no Windows (E:, D:, F:, G:, H:)
            string[] candidateLetters = { @"E:\", @"D:\", @"F:\", @"G:\", @"H:\" };
            foreach (var drive in candidateLetters)
            {
                try
                {
                    if (Directory.Exists(drive))
                    {
                        AddUniquePath(detectedPaths, drive);
                    }
                }
                catch
                {
                    // Ignora drive inacessível
                }
            }

            // 3. Fallback seguro caso nenhum USB esteja conectado
            string localDownloads = Path.Combine(ApplicationData.Current.LocalFolder.Path, "Downloads");
            try { Directory.CreateDirectory(localDownloads); } catch { }

            if (detectedPaths.Count == 0)
            {
                detectedPaths.Add(localDownloads);
                ShowError("Nenhum pendrive/SSD USB detectado. Conecte seu SSD em NTFS (com permissão ALL APPLICATION PACKAGES) ou use a pasta interna temporária.");
            }
            else
            {
                HideError();
            }

            foreach (var drivePath in detectedPaths)
            {
                string label = drivePath.Length <= 3 ? $"💾 {drivePath.TrimEnd('\\')}" : "💾 Interno";
                var btn = new Button
                {
                    Content = label,
                    Tag = drivePath,
                    Padding = new Thickness(10, 4, 10, 4),
                    CornerRadius = new CornerRadius(6)
                };
                btn.Click += async (s, args) =>
                {
                    if (s is Button b && b.Tag is string path)
                    {
                        StorageFolder known;
                        _knownDriveFolders.TryGetValue(path, out known);
                        await NavigateToFolderAsync(path, known);
                    }
                };
                DrivesPanel.Children.Add(btn);
            }

            // Carrega atalho da última pasta escolhida
            object savedObj;
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(LastFolderSettingKey, out savedObj)
                && savedObj is string savedPath
                && !string.IsNullOrWhiteSpace(savedPath)
                && Directory.Exists(savedPath))
            {
                _lastSavedFolder = savedPath;
                BtnLastFolder.Visibility = Visibility.Visible;
                await NavigateToFolderAsync(savedPath, null);
                return;
            }

            string firstDrive = detectedPaths[0];
            string gamesSub = Path.Combine(firstDrive, "Games");
            if (Directory.Exists(gamesSub))
            {
                await NavigateToFolderAsync(gamesSub, null);
            }
            else
            {
                StorageFolder firstKnown;
                _knownDriveFolders.TryGetValue(firstDrive, out firstKnown);
                await NavigateToFolderAsync(firstDrive, firstKnown);
            }
        }

        private async Task NavigateToFolderAsync(string path, StorageFolder knownFolder)
        {
            HideError();
            var items = new List<BrowserListItem>();
            StorageFolder resolvedFolder = knownFolder;

            if (resolvedFolder == null)
            {
                try
                {
                    resolvedFolder = await StorageFolder.GetFolderFromPathAsync(path);
                }
                catch
                {
                    resolvedFolder = null;
                }
            }

            // 1. Carrega subpastas
            try
            {
                var subDirs = Directory.GetDirectories(path)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name) && !HiddenSystemFolders.Contains(name))
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

                foreach (string dirName in subDirs)
                {
                    items.Add(new BrowserListItem
                    {
                        Name = dirName,
                        FullPath = Path.Combine(path, dirName),
                        IsDirectory = true,
                        DisplayText = $"📁 {dirName}",
                        SubText = "Pasta"
                    });
                }

                // No modo Extrair USB, também lista arquivos .zip, .rar e .7z da pasta atual
                if (DialogMode == FolderDialogMode.SelectArchiveToExtract)
                {
                    var archives = Directory.EnumerateFiles(path)
                        .Where(ArchiveExtractor.IsSupportedArchive)
                        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                    foreach (string filePath in archives)
                    {
                        string fName = Path.GetFileName(filePath);
                        string sizeText = string.Empty;
                        try
                        {
                            var fi = new FileInfo(filePath);
                            sizeText = FormatBytes(fi.Length);
                        }
                        catch { }

                        items.Add(new BrowserListItem
                        {
                            Name = fName,
                            FullPath = filePath,
                            IsDirectory = false,
                            DisplayText = $"📦 {fName}",
                            SubText = sizeText
                        });
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                if (resolvedFolder != null)
                {
                    try
                    {
                        var folders = await resolvedFolder.GetFoldersAsync();
                        foreach (var f in folders.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                        {
                            if (!HiddenSystemFolders.Contains(f.Name))
                            {
                                items.Add(new BrowserListItem
                                {
                                    Name = f.Name,
                                    FullPath = f.Path,
                                    IsDirectory = true,
                                    DisplayText = $"📁 {f.Name}",
                                    SubText = "Pasta"
                                });
                            }
                        }

                        if (DialogMode == FolderDialogMode.SelectArchiveToExtract)
                        {
                            var files = await resolvedFolder.GetFilesAsync();
                            foreach (var file in files.Where(x => ArchiveExtractor.IsSupportedArchive(x.Name)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                            {
                                string sizeText = string.Empty;
                                try
                                {
                                    var props = await file.GetBasicPropertiesAsync();
                                    sizeText = FormatBytes((long)props.Size);
                                }
                                catch { }

                                items.Add(new BrowserListItem
                                {
                                    Name = file.Name,
                                    FullPath = file.Path,
                                    IsDirectory = false,
                                    DisplayText = $"📦 {file.Name}",
                                    SubText = sizeText
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ShowError($"Sem permissão para abrir '{path}': {ex.Message}");
                        return;
                    }
                }
                else
                {
                    ShowError($"Sem permissão para abrir '{path}'. Confirme se o SSD está em NTFS com permissão 'ALL APPLICATION PACKAGES' (*S-1-15-2-1).");
                    return;
                }
            }
            catch (Exception ex)
            {
                ShowError($"Não foi possível acessar '{path}': {ex.Message}");
                return;
            }

            _currentPath = path;
            _currentStorageFolder = resolvedFolder;
            CurrentPathText.Text = _currentPath;
            FoldersListView.ItemsSource = items;

            if (DialogMode == FolderDialogMode.SelectArchiveToExtract)
            {
                SelectedArchiveFilePath = null;
                SelectedArchiveText.Text = "Clique em um arquivo 📦 .zip, .rar ou .7z na lista acima para extrair.";
                EmptyFolderHint.Text = "Nenhuma pasta ou arquivo .zip / .rar / .7z encontrado aqui.";
            }
            else
            {
                EmptyFolderHint.Text = "Nenhuma subpasta aqui. Você pode salvar diretamente nesta pasta ou criar uma nova.";
            }

            EmptyFolderHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateFreeSpaceInfo(_currentPath);
        }

        private void UpdateFreeSpaceInfo(string path)
        {
            try
            {
                string root = Path.GetPathRoot(path);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        FreeSpaceText.Text = $"Livre em {root}: {FormatBytes(Math.Max(0L, di.AvailableFreeSpace))}";
                        return;
                    }
                }
            }
            catch
            {
                // Ignora se DriveInfo não estiver disponível
            }
            FreeSpaceText.Text = string.Empty;
        }

        private async void FoldersListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            var clicked = e.ClickedItem as BrowserListItem;
            if (clicked == null || string.IsNullOrWhiteSpace(_currentPath)) return;

            if (clicked.IsDirectory)
            {
                StorageFolder childFolder = null;
                if (_currentStorageFolder != null)
                {
                    try { childFolder = await _currentStorageFolder.GetFolderAsync(clicked.Name); } catch { }
                }
                await NavigateToFolderAsync(clicked.FullPath, childFolder);
            }
            else if (DialogMode == FolderDialogMode.SelectArchiveToExtract)
            {
                HideError();
                SelectedArchiveFilePath = clicked.FullPath;
                SelectedArchiveText.Text = $"Selecionado para extrair: 📦 {clicked.Name} ({clicked.SubText})";
            }
        }

        private async void BtnUpFolder_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_currentPath)) return;
            try
            {
                var parent = Directory.GetParent(_currentPath.TrimEnd(Path.DirectorySeparatorChar));
                if (parent != null)
                {
                    string parentPath = parent.FullName;
                    StorageFolder parentKnown;
                    _knownDriveFolders.TryGetValue(NormalizePath(parentPath), out parentKnown);
                    await NavigateToFolderAsync(parentPath, parentKnown);
                }
            }
            catch
            {
                // Já está na raiz
            }
        }

        private async void BtnLastFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_lastSavedFolder) && Directory.Exists(_lastSavedFolder))
            {
                await NavigateToFolderAsync(_lastSavedFolder, null);
            }
        }

        private void BtnNewFolder_Click(object sender, RoutedEventArgs e)
        {
            NewFolderNameBox.Text = string.Empty;
            NewFolderPanel.Visibility = Visibility.Visible;
            NewFolderNameBox.Focus(FocusState.Programmatic);
        }

        private void BtnCancelNewFolder_Click(object sender, RoutedEventArgs e)
        {
            NewFolderPanel.Visibility = Visibility.Collapsed;
        }

        private async void BtnConfirmNewFolder_Click(object sender, RoutedEventArgs e)
        {
            HideError();
            string cleanName = SanitizeFolderName(NewFolderNameBox.Text);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                ShowError("Digite um nome válido para a nova pasta.");
                return;
            }

            try
            {
                string target = Path.Combine(_currentPath, cleanName);
                StorageFolder created = null;

                try
                {
                    Directory.CreateDirectory(target);
                }
                catch (UnauthorizedAccessException)
                {
                    if (_currentStorageFolder != null)
                    {
                        created = await _currentStorageFolder.CreateFolderAsync(cleanName, CreationCollisionOption.OpenIfExists);
                        target = created.Path;
                    }
                    else
                    {
                        throw;
                    }
                }

                NewFolderPanel.Visibility = Visibility.Collapsed;
                await NavigateToFolderAsync(target, created);
            }
            catch (Exception ex)
            {
                ShowError($"Não foi possível criar a pasta: {ex.Message}");
            }
        }

        private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                HideError();

                if (string.IsNullOrWhiteSpace(_currentPath))
                {
                    ShowError("Selecione uma pasta válida antes de continuar.");
                    args.Cancel = true;
                    return;
                }

                if (DialogMode == FolderDialogMode.SelectArchiveToExtract)
                {
                    bool archiveExists = await CheckFileExistsAsync(SelectedArchiveFilePath);
                    if (!archiveExists)
                    {
                        ShowError("Clique primeiro em um arquivo 📦 .zip, .rar ou .7z válido na lista acima.");
                        args.Cancel = true;
                        return;
                    }

                    string writeErrorExtract = await TestDirectoryWritableAsync(_currentPath, _currentStorageFolder);
                    if (!string.IsNullOrEmpty(writeErrorExtract))
                    {
                        ShowError(writeErrorExtract);
                        args.Cancel = true;
                        return;
                    }

                    SelectedFolderPath = _currentPath;
                    SelectedStorageFolder = _currentStorageFolder;
                    SelectedFileName = Path.GetFileName(SelectedArchiveFilePath);
                    AutoExtractAfterDownload = true;
                    DeleteArchiveAfterExtract = ChkDeleteArchive.IsChecked == true;
                    ExtractIntoSubfolder = ChkCreateSubfolder.IsChecked == true;
                }
                else
                {
                    string cleanFile = SanitizeFileName(FileNameBox.Text);
                    if (string.IsNullOrWhiteSpace(cleanFile))
                    {
                        ShowError("Informe um nome de arquivo válido.");
                        args.Cancel = true;
                        return;
                    }

                    string writeError = await TestDirectoryWritableAsync(_currentPath, _currentStorageFolder);
                    if (!string.IsNullOrEmpty(writeError))
                    {
                        ShowError(writeError);
                        args.Cancel = true;
                        return;
                    }

                    SelectedFolderPath = _currentPath;
                    SelectedStorageFolder = _currentStorageFolder;
                    SelectedFileName = cleanFile;
                    AutoExtractAfterDownload = ArchiveExtractor.IsSupportedArchive(cleanFile) && ChkAutoExtract.IsChecked == true;
                    DeleteArchiveAfterExtract = AutoExtractAfterDownload && ChkDeleteArchive.IsChecked == true;
                    ExtractIntoSubfolder = AutoExtractAfterDownload && ChkCreateSubfolder.IsChecked == true;
                }

                try
                {
                    ApplicationData.Current.LocalSettings.Values[LastFolderSettingKey] = _currentPath;
                }
                catch
                {
                    // Não bloqueia se falhar ao salvar preferência
                }
            }
            finally
            {
                deferral.Complete();
            }
        }

        private static async Task<bool> CheckFileExistsAsync(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            try
            {
                if (File.Exists(filePath)) return true;
            }
            catch
            {
                // Tenta fallback WinRT abaixo (Xbox USB)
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

        private static async Task<string> TestDirectoryWritableAsync(string folderPath, StorageFolder storageFolder)
        {
            string probeName = $".nilpedia_test_{Guid.NewGuid():N}.tmp";
            string probePath = Path.Combine(folderPath, probeName);

            try
            {
                File.WriteAllBytes(probePath, new byte[0]);
                File.Delete(probePath);
                return string.Empty;
            }
            catch (UnauthorizedAccessException)
            {
                if (storageFolder != null)
                {
                    try
                    {
                        StorageFile testFile = await storageFolder.CreateFileAsync(probeName, CreationCollisionOption.ReplaceExisting);
                        await testFile.DeleteAsync(StorageDeleteOption.PermanentDelete);
                        return string.Empty;
                    }
                    catch
                    {
                        // Continua para mensagem abaixo
                    }
                }
                return "Sem permissão de gravação nesta pasta! Verifique se o SSD está em NTFS com permissão total para 'ALL APPLICATION PACKAGES' (*S-1-15-2-1).";
            }
            catch (Exception ex)
            {
                return $"Não é possível gravar nesta pasta: {ex.Message}";
            }
        }

        private static string NormalizePath(string path)
        {
            return path.EndsWith("\\") ? path : path + "\\";
        }

        private static void AddUniquePath(List<string> list, string path)
        {
            string normalized = NormalizePath(path);
            if (!list.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(normalized);
            }
        }

        public static string SanitizeFileName(string rawName)
        {
            string trimmed = (rawName ?? string.Empty).Trim().Replace('\\', '/');
            int slashIdx = trimmed.LastIndexOf('/');
            string name = slashIdx >= 0 ? trimmed.Substring(slashIdx + 1) : trimmed;
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            name = name.Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..")
            {
                return "download.bin";
            }
            return name;
        }

        private static string SanitizeFolderName(string rawName)
        {
            string name = (rawName ?? string.Empty).Trim();
            if (name.Contains("/") || name.Contains("\\"))
            {
                return string.Empty;
            }
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            name = name.Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..")
            {
                return string.Empty;
            }
            return name;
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

        private void ShowError(string msg)
        {
            ErrorText.Text = msg;
            ErrorText.Visibility = Visibility.Visible;
        }

        private void HideError()
        {
            ErrorText.Text = string.Empty;
            ErrorText.Visibility = Visibility.Collapsed;
        }
    }
}
