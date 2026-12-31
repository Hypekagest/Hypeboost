using System.IO;

namespace HypeBoost;

/// <summary>
/// GPU &amp; DirectX Shader Cache Doctor (AMD Adrenalin, NVIDIA, Windows DirectX):
/// - Audits live disk usage of shader caches (a primary source of cyclic DX12/UE5 stutter after driver updates).
/// - Safely wipes stale/corrupted shader cache files in 1 click while skipping locked in-use files and reparse points.
/// </summary>
public static class ShaderCacheService
{
    public static List<ShaderCacheFolderInfo> ScanShaderCaches(string? overrideLocalAppData = null)
    {
        string localAppData = !string.IsNullOrWhiteSpace(overrideLocalAppData)
            ? overrideLocalAppData
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var targets = new (string Id, string Vendor, string Label, string RelPath)[]
        {
            ("dx_cache", "Windows DirectX", "DirectX Shader Cache (D3DSCache)", "D3DSCache"),
            ("amd_dxcache", "AMD Radeon", "AMD Adrenalin DxCache", Path.Combine("AMD", "DxCache")),
            ("amd_dxccache", "AMD Radeon", "AMD Adrenalin DxcCache (DX12)", Path.Combine("AMD", "DxcCache")),
            ("amd_glcache", "AMD Radeon", "AMD OpenGL Cache", Path.Combine("AMD", "GLCache")),
            ("amd_vkcache", "AMD Radeon", "AMD Vulkan Cache", Path.Combine("AMD", "VkCache")),
            ("nv_dxcache", "NVIDIA", "NVIDIA DXCache", Path.Combine("NVIDIA", "DXCache")),
            ("nv_glcache", "NVIDIA", "NVIDIA GLCache", Path.Combine("NVIDIA", "GLCache")),
            ("nv_legacy", "NVIDIA", "NVIDIA Corporation NV_Cache", Path.Combine("NVIDIA Corporation", "NV_Cache"))
        };

        var result = new List<ShaderCacheFolderInfo>();
        if (string.IsNullOrWhiteSpace(localAppData)) return result;

        foreach (var t in targets)
        {
            string full = Path.Combine(localAppData, t.RelPath);
            if (!Directory.Exists(full)) continue;
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) continue;

            var (bytes, files) = MeasureDirectorySafe(full);
            result.Add(new ShaderCacheFolderInfo
            {
                Id = t.Id,
                Vendor = t.Vendor,
                Label = t.Label,
                FolderPath = full,
                Exists = true,
                SizeBytes = bytes,
                FileCount = files,
                CanClean = true
            });
        }

        return result.OrderByDescending(c => c.SizeBytes).ToList();
    }

    public static (bool Success, int DeletedFiles, int SkippedLocked, long FreedBytes, string Message) CleanCacheFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return (false, 0, 0, 0, "Cartella cache shader non trovata.");

        try
        {
            if ((File.GetAttributes(folderPath) & FileAttributes.ReparsePoint) != 0)
                return (false, 0, 0, 0, "Cartella ignorata per sicurezza (reparse point/junction).");
        }
        catch { return (false, 0, 0, 0, "Impossibile verificare attributi della cartella."); }

        int deleted = 0;
        int skipped = 0;
        long freed = 0;

        CleanDirectoryRecursive(folderPath, rootDir: true, ref deleted, ref skipped, ref freed);

        double freedMb = freed / 1048576.0;
        string msg = deleted > 0
            ? $"Puliti {deleted} file shader ({freedMb:F1} MB liberati" + (skipped > 0 ? $", {skipped} file in uso saltati" : "") + ")."
            : (skipped > 0 ? $"Nessun file eliminato ({skipped} file attualmente in uso da Windows/driver)." : "Cache gia' pulita.");
        return (true, deleted, skipped, freed, msg);
    }

    public static (int DeletedFiles, int SkippedLocked, long FreedBytes, string Message) CleanAllCaches(IEnumerable<ShaderCacheFolderInfo> caches)
    {
        int totalDel = 0, totalSkip = 0;
        long totalFreed = 0;
        foreach (var c in caches)
        {
            if (!c.CanClean || !c.Exists) continue;
            var (_, d, s, f, _) = CleanCacheFolder(c.FolderPath);
            totalDel += d;
            totalSkip += s;
            totalFreed += f;
        }
        double mb = totalFreed / 1048576.0;
        string msg = totalDel > 0
            ? $"Cache Shader pulite: {totalDel} file eliminati ({mb:F1} MB liberati" + (totalSkip > 0 ? $", {totalSkip} in uso saltati" : "") + "). Al prossimo avvio i giochi ricompileranno shader puliti."
            : "Tutte le cache shader sono gia' pulite (o bloccate da app attive).";
        return (totalDel, totalSkip, totalFreed, msg);
    }

    private static (long Bytes, int Files) MeasureDirectorySafe(string root)
    {
        long bytes = 0;
        int count = 0;
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            if (depth > 5) continue;
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        bytes += fi.Length;
                        count++;
                    }
                    catch { }
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push((sub, depth + 1));
                    }
                    catch { }
                }
            }
            catch { }
        }
        return (bytes, count);
    }

    private static void CleanDirectoryRecursive(string dir, bool rootDir, ref int deleted, ref int skipped, ref long freed)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    var fi = new FileInfo(file);
                    long len = fi.Length;
                    if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                        fi.Attributes = FileAttributes.Normal;
                    fi.Delete();
                    deleted++;
                    freed += len;
                }
                catch
                {
                    skipped++;
                }
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    CleanDirectoryRecursive(sub, rootDir: false, ref deleted, ref skipped, ref freed);
                }
                catch { }
            }

            if (!rootDir)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, false);
                }
                catch { }
            }
        }
        catch { }
    }
}
