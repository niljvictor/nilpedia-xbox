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
    public sealed partial class FolderBrowserDialog : ContentDialog
    {
        private const string LastFolderSettingKey = "Nilpedia_LastDownloadFolder";

        public string SelectedFolderPath { get; private set; }
        public StorageFolder SelectedStorageFolder { get; private set; }
        public string SelectedFileName { get; private set; }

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

        public FolderBrowserDialog(string suggestedFileName, long? totalBytes)
        {
            this.InitializeComponent();

            FileNameBox.Text = SanitizeFileName(suggestedFileName);
            string sizeLabel = totalBytes.HasValue && totalBytes.Value > 0
                ? $" ({FormatBytes(totalBytes.Value)})"
                : string.Empty;
            FileInfoText.Text = $"Escolha a pasta no USB/SSD para salvar{sizeLabel}:";

            this.Loaded += FolderBrowserDialog_Loaded;
        }

        private async void FolderBrowserDialog_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadAvailableDrivesAsync();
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

            // 3. Fallback seguro caso nenhum USB esteja conectado: pasta local do app
            string localDownloads = Path.Combine(ApplicationData.Current.LocalFolder.Path, "Downloads");
            try { Directory.CreateDirectory(localDownloads); } catch { }

            if (detectedPaths.Count == 0)
            {
                detectedPaths.Add(localDownloads);
                ShowError("Nenhum pendrive/SSD USB detectado. Conecte seu SSD em NTFS (com permissão ALL APPLICATION PACKAGES) ou salve na pasta interna temporária.");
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

            // Carrega atalho da última pasta escolhida (sem nunca pular a escolha do usuário)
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

            // Preferência inicial: se existir pasta Games na primeira unidade USB, abre nela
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
            List<string> subDirs = null;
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

            // Tenta listar via Directory (mais rápido em NTFS com ALL APPLICATION PACKAGES)
            try
            {
                subDirs = Directory.GetDirectories(path)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name) && !HiddenSystemFolders.Contains(name))
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (UnauthorizedAccessException)
            {
                // Fallback via WinRT StorageFolder (usa o broker oficial removableStorage do Xbox)
                if (resolvedFolder != null)
                {
                    try
                    {
                        var folders = await resolvedFolder.GetFoldersAsync();
                        subDirs = folders
                            .Select(f => f.Name)
                            .Where(name => !string.IsNullOrWhiteSpace(name) && !HiddenSystemFolders.Contains(name))
                            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                            .ToList();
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
            FoldersListView.ItemsSource = subDirs;
            EmptyFolderHint.Visibility = subDirs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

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
                        FreeSpaceText.Text = $"Espaço livre em {root}: {FormatBytes(Math.Max(0L, di.AvailableFreeSpace))}";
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
            if (e.ClickedItem is string folderName && !string.IsNullOrWhiteSpace(_currentPath))
            {
                string nextPath = Path.Combine(_currentPath, folderName);
                StorageFolder childFolder = null;
                if (_currentStorageFolder != null)
                {
                    try { childFolder = await _currentStorageFolder.GetFolderAsync(folderName); } catch { }
                }
                await NavigateToFolderAsync(nextPath, childFolder);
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
                // Já está na raiz da unidade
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
                    ShowError("Selecione uma pasta válida antes de salvar.");
                    args.Cancel = true;
                    return;
                }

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

                try
                {
                    ApplicationData.Current.LocalSettings.Values[LastFolderSettingKey] = _currentPath;
                }
                catch
                {
                    // Não bloqueia o download se falhar ao salvar preferência
                }
            }
            finally
            {
                deferral.Complete();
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
                        // Continua para mensagem de erro abaixo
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
            string name = Path.GetFileName((rawName ?? string.Empty).Trim());
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            name = name.Replace("..", "_").Trim().TrimEnd('.');
            return string.IsNullOrWhiteSpace(name) ? "download.bin" : name;
        }

        private static string SanitizeFolderName(string rawName)
        {
            string name = (rawName ?? string.Empty).Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            if (name == "." || name == ".." || name.Contains(".."))
            {
                return string.Empty;
            }
            return name.Trim().TrimEnd('.');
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
