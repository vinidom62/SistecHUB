using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;

namespace SistecHub.Modulos.AcessoRemoto;

internal static class AcessoRemotoFileSystem
{
    public const int FileStreamBufferSize = AcessoRemotoProtocol.DedicatedFileChunkSize; // 256 KB
    public const string PartialFileExtension = ".sistecpart";
    private const long MaxPreallocateBytes = 8L * 1024 * 1024 * 1024; // 8 GB teto de segurança para SetLength

    public static string GetPartialFilePath(string finalPath)
    {
        if (string.IsNullOrWhiteSpace(finalPath))
            return finalPath;
        return finalPath.EndsWith(PartialFileExtension, StringComparison.OrdinalIgnoreCase)
            ? finalPath
            : finalPath + PartialFileExtension;
    }

    public static void TryDeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private sealed class ActiveUploadStream : IDisposable
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly string FinalPath;
        public readonly string PartPath;
        public FileStream? Stream;
        private int _disposed;

        public ActiveUploadStream(string finalPath, string partPath, FileStream stream)
        {
            FinalPath = finalPath;
            PartPath = partPath;
            Stream = stream;
        }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Gate.Wait();
            try
            {
                try { Stream?.Dispose(); } catch { }
                Stream = null;
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    private static readonly ConcurrentDictionary<string, ActiveUploadStream> ActiveUploadStreams =
        new(StringComparer.OrdinalIgnoreCase);

    private static void TryPreallocate(FileStream fs, long totalSize)
    {
        if (totalSize <= FileStreamBufferSize || totalSize > MaxPreallocateBytes)
            return;

        try
        {
            fs.SetLength(totalSize);
            if (fs.Position != 0)
                fs.Seek(0, SeekOrigin.Begin);
        }
        catch
        {
            // Se o sistema de arquivos não permitir pré-alocação, segue gravação incremental normal.
        }
    }

    public static List<string> GetDrives()
    {
        var drives = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!string.IsNullOrWhiteSpace(d.Name))
                    drives.Add(d.Name);
            }
        }
        catch
        {
            // Fallback abaixo
        }

        if (drives.Count == 0)
            drives.Add(@"C:\");

        return drives;
    }

    public static string ResolvePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return @"C:\";

        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith("DESKTOP\\", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("DESKTOP/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "DESKTOP", StringComparison.OrdinalIgnoreCase))
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop)
                || desktop.Contains("systemprofile", StringComparison.OrdinalIgnoreCase))
            {
                desktop = @"C:\Users\Public\Desktop";
            }

            var desktopRoot = Path.GetFullPath(desktop);
            if (trimmed.Length <= 7)
                return desktopRoot;

            var rel = trimmed[8..].Replace('/', '\\').TrimStart('\\');
            if (string.IsNullOrWhiteSpace(rel))
                return desktopRoot;

            var combined = Path.GetFullPath(Path.Combine(desktopRoot, rel));
            var desktopRootWithSep = desktopRoot.EndsWith(Path.DirectorySeparatorChar)
                ? desktopRoot
                : desktopRoot + Path.DirectorySeparatorChar;

            if (!combined.StartsWith(desktopRootWithSep, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(combined, desktopRoot, StringComparison.OrdinalIgnoreCase))
            {
                var safeName = Path.GetFileName(rel);
                return string.IsNullOrWhiteSpace(safeName) ? desktopRoot : Path.Combine(desktopRoot, safeName);
            }

            return combined;
        }

        return trimmed;
    }

    public static (List<AcessoRemotoFileEntry> Entries, List<string> Drives, string ResolvedPath, string? ErrorMessage) ListDirectory(string? dirPath)
    {
        var drives = GetDrives();

        if (string.IsNullOrWhiteSpace(dirPath) || string.Equals(dirPath.Trim(), "DRIVES", StringComparison.OrdinalIgnoreCase))
        {
            var driveEntries = drives
                .Select(d => new AcessoRemotoFileEntry
                {
                    Name = d,
                    IsDir = true,
                    Size = 0,
                    ModTime = "-",
                })
                .ToList();
            return (driveEntries, drives, "DRIVES", null);
        }

        string cleanPath;
        try
        {
            cleanPath = Path.GetFullPath(ResolvePath(dirPath));
        }
        catch
        {
            cleanPath = ResolvePath(dirPath);
        }

        try
        {
            var dirInfo = new DirectoryInfo(cleanPath);
            if (!dirInfo.Exists)
                return (new List<AcessoRemotoFileEntry>(), drives, cleanPath, $"Diretório não encontrado: {cleanPath}");

            var dirs = new List<AcessoRemotoFileEntry>();
            var files = new List<AcessoRemotoFileEntry>();

            foreach (var entry in dirInfo.EnumerateFileSystemInfos())
            {
                try
                {
                    bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                    long size = 0;
                    if (!isDir && entry is FileInfo fi)
                        size = fi.Length;

                    var item = new AcessoRemotoFileEntry
                    {
                        Name = entry.Name,
                        IsDir = isDir,
                        Size = size,
                        ModTime = entry.LastWriteTime.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
                    };

                    if (isDir)
                        dirs.Add(item);
                    else
                        files.Add(item);
                }
                catch
                {
                    // Ignora entradas inacessíveis individualmente
                }
            }

            dirs.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            var result = new List<AcessoRemotoFileEntry>(dirs.Count + files.Count);
            result.AddRange(dirs);
            result.AddRange(files);

            return (result, drives, cleanPath, null);
        }
        catch (Exception ex)
        {
            return (new List<AcessoRemotoFileEntry>(), drives, cleanPath, $"falha ao ler diretório: {ex.Message}");
        }
    }

    public static (byte[] Chunk, long TotalSize, bool IsLast) ReadFileChunk(string filePath, long offset, int chunkSize)
    {
        filePath = ResolvePath(filePath);
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: FileStreamBufferSize, FileOptions.SequentialScan);
        long totalSize = fs.Length;

        if (offset >= totalSize)
            return (Array.Empty<byte>(), totalSize, true);

        fs.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[chunkSize];
        int read = fs.Read(buf, 0, chunkSize);
        if (read < buf.Length)
            Array.Resize(ref buf, read);

        bool isLast = (offset + read) >= totalSize;
        return (buf, totalSize, isLast);
    }

    public static void WriteFileChunk(string filePath, long offset, byte[] chunk, bool isLast = false, long totalSize = -1)
    {
        var resolvedPath = Path.GetFullPath(ResolvePath(filePath));
        var partPath = GetPartialFilePath(resolvedPath);
        var parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        // Caminho rápido para arquivos enviados em chunk único (grava em .sistecpart e renomeia ao final)
        if (offset == 0 && isLast)
        {
            CloseActiveUpload(resolvedPath, deletePartialFile: true);
            try
            {
                using (var singleFs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: FileStreamBufferSize, FileOptions.SequentialScan))
                {
                    if (chunk.Length > 0)
                        singleFs.Write(chunk, 0, chunk.Length);
                    singleFs.Flush();
                }

                if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                    File.Move(partPath, resolvedPath, overwrite: true);
            }
            catch
            {
                if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                    TryDeleteFileQuietly(partPath);
                throw;
            }
            return;
        }

        if (offset == 0)
        {
            CloseActiveUpload(resolvedPath, deletePartialFile: true);
            var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: FileStreamBufferSize, FileOptions.SequentialScan);
            var active = new ActiveUploadStream(resolvedPath, partPath, fs);
            bool failed = true;
            active.Gate.Wait();
            try
            {
                ActiveUploadStreams[resolvedPath] = active;
                TryPreallocate(fs, totalSize);
                if (chunk.Length > 0)
                    fs.Write(chunk, 0, chunk.Length);
                failed = false;
            }
            finally
            {
                active.Gate.Release();
                if (failed)
                {
                    ActiveUploadStreams.TryRemove(new KeyValuePair<string, ActiveUploadStream>(resolvedPath, active));
                    active.Dispose();
                    if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                        TryDeleteFileQuietly(partPath);
                }
            }
            return;
        }

        while (true)
        {
            if (!ActiveUploadStreams.TryGetValue(resolvedPath, out var existingEntry) || existingEntry.IsDisposed)
            {
                var fs = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, bufferSize: FileStreamBufferSize, FileOptions.SequentialScan);
                var newEntry = new ActiveUploadStream(resolvedPath, partPath, fs);
                existingEntry = ActiveUploadStreams.AddOrUpdate(resolvedPath, newEntry, (_, old) => old.IsDisposed ? newEntry : old);
                if (!ReferenceEquals(existingEntry, newEntry))
                    newEntry.Dispose();
            }

            bool retry = false;
            bool failed = false;
            existingEntry.Gate.Wait();
            try
            {
                var s = existingEntry.Stream;
                if (existingEntry.IsDisposed || s is null)
                {
                    retry = true;
                }
                else
                {
                    if (s.Position != offset)
                        s.Seek(offset, SeekOrigin.Begin);

                    if (chunk.Length > 0)
                        s.Write(chunk, 0, chunk.Length);

                    if (isLast)
                    {
                        long finalEnd = offset + chunk.Length;
                        if (s.Length != finalEnd)
                            s.SetLength(finalEnd);
                        s.Flush();
                    }
                }
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                existingEntry.Gate.Release();
                if (failed)
                {
                    ActiveUploadStreams.TryRemove(new KeyValuePair<string, ActiveUploadStream>(resolvedPath, existingEntry));
                    existingEntry.Dispose();
                    if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                        TryDeleteFileQuietly(partPath);
                }
            }

            if (retry)
                continue;

            if (isLast)
            {
                ActiveUploadStreams.TryRemove(new KeyValuePair<string, ActiveUploadStream>(resolvedPath, existingEntry));
                existingEntry.Dispose();
                if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Move(partPath, resolvedPath, overwrite: true);
                    }
                    catch
                    {
                        TryDeleteFileQuietly(partPath);
                        throw;
                    }
                }
            }
            return;
        }
    }

    public static async Task WriteFileChunkAsync(
        string filePath,
        long offset,
        ReadOnlyMemory<byte> chunk,
        bool isLast = false,
        long totalSize = -1,
        CancellationToken ct = default)
    {
        var resolvedPath = Path.GetFullPath(ResolvePath(filePath));
        var partPath = GetPartialFilePath(resolvedPath);
        var parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        // Caminho rápido para arquivos enviados em chunk único (grava em .sistecpart e renomeia ao final)
        if (offset == 0 && isLast)
        {
            ct.ThrowIfCancellationRequested();
            CloseActiveUpload(resolvedPath, deletePartialFile: true);
            try
            {
                await using (var singleFs = new FileStream(
                    partPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read,
                    bufferSize: FileStreamBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (!chunk.IsEmpty)
                        await singleFs.WriteAsync(chunk, ct).ConfigureAwait(false);
                    await singleFs.FlushAsync(ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                    File.Move(partPath, resolvedPath, overwrite: true);
            }
            catch
            {
                if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                    TryDeleteFileQuietly(partPath);
                throw;
            }
            return;
        }

        if (offset == 0)
        {
            ct.ThrowIfCancellationRequested();
            CloseActiveUpload(resolvedPath, deletePartialFile: true);
            var fs = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: FileStreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var active = new ActiveUploadStream(resolvedPath, partPath, fs);
            bool failed = true;
            active.Gate.Wait();
            try
            {
                ActiveUploadStreams[resolvedPath] = active;
                TryPreallocate(fs, totalSize);
                if (!chunk.IsEmpty)
                    await fs.WriteAsync(chunk, ct).ConfigureAwait(false);
                failed = false;
            }
            finally
            {
                active.Gate.Release();
                if (failed)
                {
                    ActiveUploadStreams.TryRemove(new KeyValuePair<string, ActiveUploadStream>(resolvedPath, active));
                    active.Dispose();
                    if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                        TryDeleteFileQuietly(partPath);
                }
            }
            return;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (!ActiveUploadStreams.TryGetValue(resolvedPath, out var existingEntry) || existingEntry.IsDisposed)
            {
                var fs = new FileStream(
                    partPath,
                    FileMode.OpenOrCreate,
                    FileAccess.Write,
                    FileShare.Read,
                    bufferSize: FileStreamBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var newEntry = new ActiveUploadStream(resolvedPath, partPath, fs);
                existingEntry = ActiveUploadStreams.AddOrUpdate(resolvedPath, newEntry, (_, old) => old.IsDisposed ? newEntry : old);
                if (!ReferenceEquals(existingEntry, newEntry))
                    newEntry.Dispose();
            }

            bool retry = false;
            bool failed = false;
            await existingEntry.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var s = existingEntry.Stream;
                if (existingEntry.IsDisposed || s is null)
                {
                    retry = true;
                }
                else
                {
                    if (s.Position != offset)
                        s.Seek(offset, SeekOrigin.Begin);

                    if (!chunk.IsEmpty)
                        await s.WriteAsync(chunk, ct).ConfigureAwait(false);

                    if (isLast)
                    {
                        long finalEnd = offset + chunk.Length;
                        if (s.Length != finalEnd)
                            s.SetLength(finalEnd);
                        await s.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                existingEntry.Gate.Release();
                if (failed)
                {
                    ActiveUploadStreams.TryRemove(new KeyValuePair<string, ActiveUploadStream>(resolvedPath, existingEntry));
                    existingEntry.Dispose();
                    if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                        TryDeleteFileQuietly(partPath);
                }
            }

            if (retry)
                continue;

            if (isLast)
            {
                ActiveUploadStreams.TryRemove(new KeyValuePair<string, ActiveUploadStream>(resolvedPath, existingEntry));
                existingEntry.Dispose();
                if (!string.Equals(partPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        File.Move(partPath, resolvedPath, overwrite: true);
                    }
                    catch
                    {
                        TryDeleteFileQuietly(partPath);
                        throw;
                    }
                }
            }
            return;
        }
    }

    public static void CloseActiveUpload(string? filePath, bool deletePartialFile = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        string resolvedPath;
        try
        {
            resolvedPath = Path.GetFullPath(ResolvePath(filePath));
        }
        catch
        {
            resolvedPath = ResolvePath(filePath);
        }

        string? partPath = null;
        if (ActiveUploadStreams.TryRemove(resolvedPath, out var active))
        {
            partPath = active.PartPath;
            active.Dispose();
        }

        if (deletePartialFile)
        {
            string effectivePartPath = partPath ?? GetPartialFilePath(resolvedPath);
            if (!string.Equals(effectivePartPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFileQuietly(effectivePartPath);
            }
        }
    }

    public static void AbortActiveUpload(string? filePath)
    {
        CloseActiveUpload(filePath, deletePartialFile: true);
    }

    public static void CloseAllActiveUploads(bool deletePartialFiles = true)
    {
        foreach (var key in ActiveUploadStreams.Keys)
        {
            if (ActiveUploadStreams.TryRemove(key, out var active))
            {
                active.Dispose();
                if (deletePartialFiles)
                {
                    if (!string.Equals(active.PartPath, active.FinalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFileQuietly(active.PartPath);
                    }
                }

                try
                {
                    var fileName = Path.GetFileName(key);
                    if (fileName.StartsWith("sistec_extract_", StringComparison.OrdinalIgnoreCase) &&
                        fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFileQuietly(GetPartialFilePath(key));
                        TryDeleteFileQuietly(key);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public static void ExtractZipSafe(string zipFilePath, string destinationDir)
    {
        var destFullPath = Path.GetFullPath(ResolvePath(destinationDir));
        Directory.CreateDirectory(destFullPath);

        var destRootWithSep = destFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? destFullPath
            : destFullPath + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            var rawRelPath = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar);

            if (string.IsNullOrWhiteSpace(rawRelPath))
                continue;

            bool isDirectoryEntry = string.IsNullOrEmpty(entry.Name) ||
                                    entry.FullName.EndsWith('/') ||
                                    entry.FullName.EndsWith('\\');

            var safeRelPath = AcessoRemotoClipboard.SanitizeRelativePath(rawRelPath, entry.Name);
            if (string.IsNullOrWhiteSpace(safeRelPath))
                continue;

            string targetPath;
            try
            {
                targetPath = Path.GetFullPath(Path.Combine(destFullPath, safeRelPath));
            }
            catch
            {
                continue;
            }

            if (!targetPath.StartsWith(destRootWithSep, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(targetPath, destFullPath, StringComparison.OrdinalIgnoreCase))
            {
                // Bloqueia tentativa de Path Traversal (ZipSlip)
                continue;
            }

            if (isDirectoryEntry)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
                Directory.CreateDirectory(parentDir);

            CloseActiveUpload(targetPath, deletePartialFile: true);
            var partTarget = GetPartialFilePath(targetPath);
            try
            {
                using (var entryStream = entry.Open())
                using (var outStream = new FileStream(partTarget, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: FileStreamBufferSize, FileOptions.SequentialScan))
                {
                    entryStream.CopyTo(outStream, FileStreamBufferSize);
                }

                if (!string.Equals(partTarget, targetPath, StringComparison.OrdinalIgnoreCase))
                    File.Move(partTarget, targetPath, overwrite: true);
            }
            catch
            {
                if (!string.Equals(partTarget, targetPath, StringComparison.OrdinalIgnoreCase))
                    TryDeleteFileQuietly(partTarget);
                throw;
            }

            try
            {
                File.SetLastWriteTimeUtc(targetPath, entry.LastWriteTime.UtcDateTime);
            }
            catch
            {
                // Ignora caso não seja possível restaurar o timestamp
            }
        }
    }

    public static void DeleteFileOrDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        path = ResolvePath(path);
        CloseActiveUpload(path, deletePartialFile: true);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    public static void CreateDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        path = ResolvePath(path);
        Directory.CreateDirectory(path);
    }
}

