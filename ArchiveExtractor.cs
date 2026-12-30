using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using Windows.Storage;

namespace NilpediaXbox
{
    public sealed class ExtractionProgress
    {
        public string CurrentEntryName { get; set; }
        public int ExtractedFiles { get; set; }
        public int TotalFiles { get; set; }
        public long ExtractedBytes { get; set; }
        public long TotalBytes { get; set; }
        public double Percent { get; set; }
    }

    public sealed class ExtractionResult
    {
        public int FilesExtracted { get; set; }
        public long BytesExtracted { get; set; }
        public string DestinationDirectory { get; set; }
        public bool SourceArchiveDeleted { get; set; }
        public string FirstExtractedFileName { get; set; }
    }

    public static class ArchiveExtractor
    {
        private static readonly HashSet<string> SupportedArchiveExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".rar", ".7z"
        };

        static ArchiveExtractor()
        {
            try
            {
                // Garante suporte a nomes acentuados (CP437 / CP1252) em .zip e .rar antigos no UWP
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            }
            catch
            {
                // Ignora se já registrado ou indisponível no ambiente
            }
        }

        public static bool IsSupportedArchive(string fileNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrPath)) return false;
            string ext = Path.GetExtension(fileNameOrPath);
            return !string.IsNullOrEmpty(ext) && SupportedArchiveExtensions.Contains(ext);
        }

        public static async Task<ExtractionResult> ExtractArchiveAsync(
            string archiveFilePath,
            string destinationFolderPath,
            StorageFolder destinationStorageFolder,
            bool createGameSubfolder,
            bool deleteArchiveAfterSuccess,
            IProgress<ExtractionProgress> progress,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(archiveFilePath))
            {
                throw new ArgumentException("O caminho do arquivo compactado é inválido.", nameof(archiveFilePath));
            }

            if (string.IsNullOrWhiteSpace(destinationFolderPath))
            {
                throw new ArgumentException("A pasta de destino é inválida.", nameof(destinationFolderPath));
            }

            // Verifica existência via Win32 com fallback para WinRT StorageFile (Xbox USB)
            StorageFile sourceStorageFile = null;
            bool existsWin32 = false;
            try
            {
                existsWin32 = File.Exists(archiveFilePath);
            }
            catch
            {
                existsWin32 = false;
            }

            if (!existsWin32)
            {
                try
                {
                    sourceStorageFile = await StorageFile.GetFileFromPathAsync(archiveFilePath);
                }
                catch
                {
                    throw new FileNotFoundException("O arquivo compactado não foi encontrado no disco.", archiveFilePath);
                }
            }

            string finalDestFolder = destinationFolderPath;
            StorageFolder finalStorageFolder = destinationStorageFolder;

            if (finalStorageFolder == null)
            {
                try
                {
                    finalStorageFolder = await StorageFolder.GetFolderFromPathAsync(finalDestFolder);
                }
                catch
                {
                    finalStorageFolder = null;
                }
            }

            if (createGameSubfolder)
            {
                string rawFolderName = Path.GetFileNameWithoutExtension(archiveFilePath);
                string safeSubName = SanitizeSegment(rawFolderName);
                if (string.IsNullOrWhiteSpace(safeSubName) || safeSubName == "." || safeSubName == "..")
                {
                    safeSubName = "Extraido";
                }

                finalDestFolder = Path.Combine(destinationFolderPath, safeSubName);
                try
                {
                    Directory.CreateDirectory(finalDestFolder);
                }
                catch (UnauthorizedAccessException)
                {
                    if (finalStorageFolder != null)
                    {
                        finalStorageFolder = await finalStorageFolder.CreateFolderAsync(safeSubName, CreationCollisionOption.OpenIfExists);
                        finalDestFolder = finalStorageFolder.Path;
                    }
                    else
                    {
                        throw;
                    }
                }
            }

            string ext = Path.GetExtension(archiveFilePath).ToLowerInvariant();
            ExtractionResult result = await Task.Run(async () =>
            {
                Stream activeStream = null;
                try
                {
                    activeStream = await OpenArchiveReadStreamAsync(archiveFilePath, sourceStorageFile);
                    if (ext == ".zip")
                    {
                        try
                        {
                            return await ExtractZipNativeAsync(activeStream, archiveFilePath, finalDestFolder, finalStorageFolder, progress, ct);
                        }
                        catch (InvalidDataException)
                        {
                            // Reabre stream limpo para fallback SharpCompress (ZIP Deflate64 / LZMA / não padrão)
                            activeStream.Dispose();
                            activeStream = null;
                            activeStream = await OpenArchiveReadStreamAsync(archiveFilePath, sourceStorageFile);
                            return await ExtractWithSharpCompressAsync(activeStream, archiveFilePath, finalDestFolder, finalStorageFolder, progress, ct);
                        }
                        catch (NotSupportedException)
                        {
                            activeStream.Dispose();
                            activeStream = null;
                            activeStream = await OpenArchiveReadStreamAsync(archiveFilePath, sourceStorageFile);
                            return await ExtractWithSharpCompressAsync(activeStream, archiveFilePath, finalDestFolder, finalStorageFolder, progress, ct);
                        }
                    }
                    else
                    {
                        return await ExtractWithSharpCompressAsync(activeStream, archiveFilePath, finalDestFolder, finalStorageFolder, progress, ct);
                    }
                }
                finally
                {
                    activeStream?.Dispose();
                }
            }, ct);

            result.DestinationDirectory = finalDestFolder;

            // Só apaga o arquivo compactado depois que 100% da extração concluiu sem erros e nenhum arquivo extraído sobrescreveu a origem
            if (deleteArchiveAfterSuccess && result.FilesExtracted > 0)
            {
                try
                {
                    if (File.Exists(archiveFilePath))
                    {
                        File.Delete(archiveFilePath);
                        result.SourceArchiveDeleted = true;
                    }
                    else if (sourceStorageFile != null)
                    {
                        await sourceStorageFile.DeleteAsync(StorageDeleteOption.PermanentDelete);
                        result.SourceArchiveDeleted = true;
                    }
                }
                catch
                {
                    try
                    {
                        StorageFile sf = sourceStorageFile ?? await StorageFile.GetFileFromPathAsync(archiveFilePath);
                        await sf.DeleteAsync(StorageDeleteOption.PermanentDelete);
                        result.SourceArchiveDeleted = true;
                    }
                    catch
                    {
                        result.SourceArchiveDeleted = false;
                    }
                }
            }

            return result;
        }

        private static async Task<Stream> OpenArchiveReadStreamAsync(string archiveFilePath, StorageFile cachedStorageFile)
        {
            try
            {
                return new FileStream(archiveFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            }
            catch (UnauthorizedAccessException)
            {
                StorageFile sf = cachedStorageFile ?? await StorageFile.GetFileFromPathAsync(archiveFilePath);
                return await sf.OpenStreamForReadAsync();
            }
        }

        private static async Task<Stream> OpenOutputStreamAsync(
            string destinationRoot,
            StorageFolder destinationStorageFolder,
            List<string> cleanSegments,
            string fullTargetPath)
        {
            try
            {
                string targetDir = Path.GetDirectoryName(fullTargetPath);
                if (!string.IsNullOrEmpty(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }
                return new FileStream(fullTargetPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            }
            catch (UnauthorizedAccessException)
            {
                StorageFolder current = destinationStorageFolder;
                if (current == null)
                {
                    current = await StorageFolder.GetFolderFromPathAsync(destinationRoot);
                }

                for (int i = 0; i < cleanSegments.Count - 1; i++)
                {
                    current = await current.CreateFolderAsync(cleanSegments[i], CreationCollisionOption.OpenIfExists);
                }

                string fileName = cleanSegments[cleanSegments.Count - 1];
                StorageFile outFile = await current.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
                return await outFile.OpenStreamForWriteAsync();
            }
        }

        private static async Task<ExtractionResult> ExtractZipNativeAsync(
            Stream archiveStream,
            string sourceArchivePath,
            string destinationRoot,
            StorageFolder destinationStorageFolder,
            IProgress<ExtractionProgress> progress,
            CancellationToken ct)
        {
            string fullDestRoot = NormalizeRootForPrefixCheck(destinationRoot);
            string fullSourcePath = SafeGetFullPath(sourceArchivePath);
            TryCreateDirectory(destinationRoot);

            using (var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, true))
            {
                var fileEntries = zip.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name) && !e.FullName.EndsWith("/") && !e.FullName.EndsWith("\\"))
                    .ToList();

                if (fileEntries.Count == 0)
                {
                    throw new InvalidOperationException("O arquivo .zip está vazio ou não contém arquivos extraíveis.");
                }

                long totalUncompressed = 0;
                foreach (var entry in fileEntries)
                {
                    if (entry.Length > 0)
                    {
                        totalUncompressed += entry.Length;
                    }
                }

                VerifyDiskSpace(destinationRoot, totalUncompressed);

                byte[] buffer = new byte[65536];
                long extractedBytes = 0;
                int extractedCount = 0;
                string firstFileName = null;
                var timer = Stopwatch.StartNew();

                foreach (var entry in fileEntries)
                {
                    ct.ThrowIfCancellationRequested();

                    List<string> cleanSegments;
                    string safeTargetPath = ResolveSafeOutputPath(destinationRoot, fullDestRoot, entry.FullName, out cleanSegments);

                    if (!string.IsNullOrEmpty(fullSourcePath) &&
                        string.Equals(safeTargetPath, fullSourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "O arquivo compactado contém um arquivo com o mesmo nome dele mesmo. Marque 'Extrair em subpasta com o nome do jogo' para evitar sobrescrever.");
                    }

                    string entryDisplayName = Path.GetFileName(safeTargetPath);
                    if (firstFileName == null)
                    {
                        firstFileName = entryDisplayName;
                    }

                    try
                    {
                        using (Stream entryStream = entry.Open())
                        using (Stream outStream = await OpenOutputStreamAsync(destinationRoot, destinationStorageFolder, cleanSegments, safeTargetPath))
                        {
                            int read;
                            while ((read = await entryStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                await outStream.WriteAsync(buffer, 0, read, ct);
                                extractedBytes += read;

                                if (timer.ElapsedMilliseconds >= 250)
                                {
                                    timer.Restart();
                                    ReportProgress(progress, entryDisplayName, extractedCount + 1, fileEntries.Count, extractedBytes, totalUncompressed);
                                }
                            }
                            await outStream.FlushAsync(ct);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        await TryDeleteFileAsync(safeTargetPath);
                        throw;
                    }

                    extractedCount++;
                    ReportProgress(progress, entryDisplayName, extractedCount, fileEntries.Count, extractedBytes, totalUncompressed);
                }

                return new ExtractionResult
                {
                    FilesExtracted = extractedCount,
                    BytesExtracted = extractedBytes,
                    DestinationDirectory = destinationRoot,
                    FirstExtractedFileName = firstFileName
                };
            }
        }

        private static async Task<ExtractionResult> ExtractWithSharpCompressAsync(
            Stream archiveStream,
            string sourceArchivePath,
            string destinationRoot,
            StorageFolder destinationStorageFolder,
            IProgress<ExtractionProgress> progress,
            CancellationToken ct)
        {
            string fullDestRoot = NormalizeRootForPrefixCheck(destinationRoot);
            string fullSourcePath = SafeGetFullPath(sourceArchivePath);
            TryCreateDirectory(destinationRoot);

            if (archiveStream.CanSeek)
            {
                archiveStream.Position = 0;
            }

            var options = new ReaderOptions
            {
                LookForHeader = true,
                LeaveStreamOpen = true
            };

            try
            {
                using (IArchive archive = ArchiveFactory.Open(archiveStream, options))
                {
                    int totalFiles = 0;
                    long totalBytes = 0;

                    foreach (var entry in archive.Entries)
                    {
                        if (entry.IsDirectory) continue;
                        if (entry.IsEncrypted)
                        {
                            throw new InvalidOperationException("Este arquivo compactado é protegido por senha e não pode ser extraído automaticamente.");
                        }
                        totalFiles++;
                        if (entry.Size > 0)
                        {
                            totalBytes += entry.Size;
                        }
                    }

                    if (totalFiles == 0)
                    {
                        throw new InvalidOperationException("O arquivo compactado está vazio ou em formato não suportado.");
                    }

                    VerifyDiskSpace(destinationRoot, totalBytes);

                    byte[] buffer = new byte[65536];
                    long extractedBytes = 0;
                    int extractedCount = 0;
                    string firstFileName = null;
                    var timer = Stopwatch.StartNew();

                    // Garante posição inicial caso a varredura de metadados tenha avançado o stream
                    if (archiveStream.CanSeek)
                    {
                        archiveStream.Position = 0;
                    }

                    // ExtractAllEntries() é obrigatório para arquivos .7z e .rar sólidos com baixo consumo de RAM no Xbox
                    using (IReader reader = archive.ExtractAllEntries())
                    {
                        while (reader.MoveToNextEntry())
                        {
                            ct.ThrowIfCancellationRequested();

                            IEntry entry = reader.Entry;
                            if (entry == null || entry.IsDirectory)
                            {
                                continue;
                            }

                            if (entry.IsEncrypted)
                            {
                                throw new InvalidOperationException("Este arquivo compactado é protegido por senha.");
                            }

                            string entryKey = entry.Key;
                            if (string.IsNullOrWhiteSpace(entryKey))
                            {
                                continue;
                            }

                            List<string> cleanSegments;
                            string safeTargetPath = ResolveSafeOutputPath(destinationRoot, fullDestRoot, entryKey, out cleanSegments);

                            if (!string.IsNullOrEmpty(fullSourcePath) &&
                                string.Equals(safeTargetPath, fullSourcePath, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException(
                                    "O arquivo compactado contém um arquivo com o mesmo nome dele mesmo. Marque 'Extrair em subpasta com o nome do jogo' para evitar sobrescrever.");
                            }

                            string entryDisplayName = Path.GetFileName(safeTargetPath);
                            if (firstFileName == null)
                            {
                                firstFileName = entryDisplayName;
                            }

                            try
                            {
                                using (Stream entryStream = reader.OpenEntryStream())
                                using (Stream outStream = await OpenOutputStreamAsync(destinationRoot, destinationStorageFolder, cleanSegments, safeTargetPath))
                                {
                                    int read;
                                    while ((read = await entryStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        await outStream.WriteAsync(buffer, 0, read, ct);
                                        extractedBytes += read;

                                        if (timer.ElapsedMilliseconds >= 250)
                                        {
                                            timer.Restart();
                                            ReportProgress(progress, entryDisplayName, extractedCount + 1, totalFiles, extractedBytes, totalBytes);
                                        }
                                    }
                                    await outStream.FlushAsync(ct);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                await TryDeleteFileAsync(safeTargetPath);
                                throw;
                            }

                            extractedCount++;
                            ReportProgress(progress, entryDisplayName, extractedCount, totalFiles, extractedBytes, totalBytes);
                        }
                    }

                    return new ExtractionResult
                    {
                        FilesExtracted = extractedCount,
                        BytesExtracted = extractedBytes,
                        DestinationDirectory = destinationRoot,
                        FirstExtractedFileName = firstFileName
                    };
                }
            }
            catch (CryptographicException)
            {
                throw new InvalidOperationException("O arquivo está protegido por senha ou criptografado.");
            }
            catch (MultiVolumeExtractionException)
            {
                throw new InvalidOperationException("Este arquivo RAR é dividido em várias partes (.part1/.part2). Baixe um arquivo único ou extraia no PC.");
            }
        }

        private static void TryCreateDirectory(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (UnauthorizedAccessException)
            {
                // Será tratado pelo fallback StorageFolder em OpenOutputStreamAsync
            }
        }

        private static string SafeGetFullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void VerifyDiskSpace(string destinationRoot, long requiredBytes)
        {
            if (requiredBytes <= 0) return;

            try
            {
                string root = Path.GetPathRoot(destinationRoot);
                if (string.IsNullOrEmpty(root)) return;

                var di = new DriveInfo(root);
                if (di.IsReady && di.AvailableFreeSpace > 0)
                {
                    long neededWithMargin = requiredBytes + (32L * 1024L * 1024L);
                    if (di.AvailableFreeSpace < neededWithMargin)
                    {
                        throw new IOException(
                            $"Espaço livre insuficiente em {root}. Necessário: {FormatBytes(requiredBytes)} • Disponível: {FormatBytes(di.AvailableFreeSpace)}.");
                    }
                }
            }
            catch (IOException)
            {
                throw;
            }
            catch
            {
                // Ignora se DriveInfo não retornar espaço livre na unidade removível
            }
        }

        private static string NormalizeRootForPrefixCheck(string destinationRoot)
        {
            string full = Path.GetFullPath(destinationRoot);
            if (!full.EndsWith(Path.DirectorySeparatorChar.ToString()))
            {
                full += Path.DirectorySeparatorChar;
            }
            return full;
        }

        // Proteção rígida contra Zip Slip / Path Traversal (permite reticências "..." legítimas no nome da ROM)
        private static string ResolveSafeOutputPath(
            string destinationRoot,
            string normalizedFullDestRoot,
            string rawEntryKey,
            out List<string> cleanSegments)
        {
            string normalizedKey = (rawEntryKey ?? string.Empty).Replace('\\', '/').Trim();

            // Rejeita caminhos absolutos (ex: C:/... ou //server/...)
            if (normalizedKey.StartsWith("/") || (normalizedKey.Length >= 2 && normalizedKey[1] == ':'))
            {
                throw new InvalidOperationException($"Caminho absoluto bloqueado dentro do arquivo compactado: '{rawEntryKey}'.");
            }

            string[] rawSegments = normalizedKey.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            cleanSegments = new List<string>();
            foreach (string seg in rawSegments)
            {
                string trimmedSeg = seg.Trim();
                if (trimmedSeg == "." || trimmedSeg == "..")
                {
                    throw new InvalidOperationException($"Caminho inseguro detectado dentro do arquivo compactado: '{rawEntryKey}'.");
                }

                string clean = SanitizeSegment(trimmedSeg);
                if (!string.IsNullOrWhiteSpace(clean) && clean != "." && clean != "..")
                {
                    cleanSegments.Add(clean);
                }
            }

            if (cleanSegments.Count == 0)
            {
                throw new InvalidOperationException($"Entrada inválida no arquivo compactado: '{rawEntryKey}'.");
            }

            string relativePath = Path.Combine(cleanSegments.ToArray());
            string combined = Path.GetFullPath(Path.Combine(destinationRoot, relativePath));

            if (!combined.StartsWith(normalizedFullDestRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Tentativa bloqueada de extração fora da pasta de destino: '{rawEntryKey}'.");
            }

            return combined;
        }

        private static string SanitizeSegment(string segment)
        {
            string clean = (segment ?? string.Empty).Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                clean = clean.Replace(c, '_');
            }
            clean = clean.Replace(":", "_").Trim().TrimEnd('.');
            return clean;
        }

        private static void ReportProgress(
            IProgress<ExtractionProgress> progress,
            string currentEntry,
            int extractedFiles,
            int totalFiles,
            long extractedBytes,
            long totalBytes)
        {
            if (progress == null) return;

            double pct = 0;
            if (totalBytes > 0)
            {
                pct = Math.Min(100.0, (extractedBytes * 100.0) / totalBytes);
            }
            else if (totalFiles > 0)
            {
                pct = Math.Min(100.0, (extractedFiles * 100.0) / totalFiles);
            }

            progress.Report(new ExtractionProgress
            {
                CurrentEntryName = currentEntry,
                ExtractedFiles = extractedFiles,
                TotalFiles = totalFiles,
                ExtractedBytes = extractedBytes,
                TotalBytes = totalBytes,
                Percent = pct
            });
        }

        private static async Task TryDeleteFileAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    return;
                }
            }
            catch
            {
                // Fallback WinRT abaixo (Xbox USB)
            }

            try
            {
                StorageFile sf = await StorageFile.GetFileFromPathAsync(path);
                if (sf != null)
                {
                    await sf.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
            catch
            {
                // Ignora erro ao remover arquivo parcial
            }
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
    }
}
