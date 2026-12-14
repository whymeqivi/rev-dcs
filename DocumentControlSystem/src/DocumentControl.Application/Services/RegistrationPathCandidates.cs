namespace DocumentControl.Application.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Построитель узкого набора кандидатов путей для индексной фильтрации в SQLite (по IX_Packages_FolderPath),
/// исключающий полную загрузку 100K+ комплектов и 2M+ версий при регистрации.
/// </summary>
internal static class RegistrationPathCandidates
{
    public static HashSet<string> BuildAncestorAndSelfPaths(string cleanPath)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cleanPath))
            return result;

        result.Add(cleanPath);

        string norm = HierarchyValidationHelper.NormalizePath(cleanPath);
        AddHierarchyChain(norm, result);

        if (OperatingSystem.IsWindows())
        {
            string diskNorm = TryResolveWindowsDiskCasing(norm);
            if (!string.Equals(diskNorm, norm, StringComparison.Ordinal))
            {
                AddHierarchyChain(diskNorm, result);
            }
        }

        return result;
    }

    public static HashSet<string> BuildDescendantPrefixes(string cleanPath)
    {
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cleanPath))
            return prefixes;

        string norm = HierarchyValidationHelper.NormalizePath(cleanPath);
        AddPrefixVariants(norm, prefixes);

        if (OperatingSystem.IsWindows())
        {
            string diskNorm = TryResolveWindowsDiskCasing(norm);
            if (!string.Equals(diskNorm, norm, StringComparison.Ordinal))
            {
                AddPrefixVariants(diskNorm, prefixes);
            }
        }

        return prefixes;
    }

    public static async Task<HashSet<Guid>> QueryAncestorAndSelfPackageIdsAsync(
        IApplicationDbContext db,
        IEnumerable<string> ancestorAndSelfPaths,
        CancellationToken ct)
    {
        var matchedIds = new HashSet<Guid>();
        foreach (var chunk in ancestorAndSelfPaths.Chunk(400))
        {
            var ids = await db.Packages
                .AsNoTracking()
                .Where(p => chunk.Contains(p.FolderPath))
                .Select(p => p.PackageId)
                .ToListAsync(ct);

            matchedIds.UnionWith(ids);
        }

        return matchedIds;
    }

    public static async Task<HashSet<Guid>> QueryDescendantPackageIdsAsync(
        IApplicationDbContext db,
        IEnumerable<string> targetFolderPaths,
        CancellationToken ct)
    {
        var allPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in targetFolderPaths)
        {
            allPrefixes.UnionWith(BuildDescendantPrefixes(path));
        }

        var matchedIds = new HashSet<Guid>();
        foreach (var prefix in allPrefixes)
        {
            if (string.IsNullOrEmpty(prefix))
                continue;

            string upperBound = prefix[..^1] + (char)(prefix[^1] + 1);

            var ids = await db.Packages
                .AsNoTracking()
                .Where(p => string.Compare(p.FolderPath, prefix) >= 0 && string.Compare(p.FolderPath, upperBound) < 0)
                .Select(p => p.PackageId)
                .ToListAsync(ct);

            matchedIds.UnionWith(ids);
        }

        return matchedIds;
    }

    private static void AddHierarchyChain(string startPath, HashSet<string> target)
    {
        string? current = startPath;
        int guard = 0;
        while (!string.IsNullOrEmpty(current) && guard++ < 64)
        {
            AddPathVariants(current, target);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(current) && parent.StartsWith('/'))
            {
                AddPathVariants("/", target);
                break;
            }
        }
    }

    private static void AddPathVariants(string path, HashSet<string> target)
    {
        if (string.IsNullOrEmpty(path))
            return;

        string trimmed = path == "/"
            ? "/"
            : path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrEmpty(trimmed))
            return;

        AddWithDriveCaseVariants(trimmed, target);
        if (trimmed != "/")
        {
            AddWithDriveCaseVariants(trimmed + Path.DirectorySeparatorChar, target);
        }

        if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
        {
            string alt = trimmed.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AddWithDriveCaseVariants(alt, target);
            if (alt != "/")
            {
                AddWithDriveCaseVariants(alt + Path.AltDirectorySeparatorChar, target);
            }
        }
    }

    private static void AddPrefixVariants(string normPath, HashSet<string> prefixes)
    {
        if (string.IsNullOrEmpty(normPath))
            return;

        string trimmed = normPath == "/"
            ? string.Empty
            : normPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        AddWithDriveCaseVariants(trimmed + Path.DirectorySeparatorChar, prefixes);

        if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
        {
            string alt = trimmed.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AddWithDriveCaseVariants(alt + Path.AltDirectorySeparatorChar, prefixes);
        }
    }

    private static void AddWithDriveCaseVariants(string value, HashSet<string> set)
    {
        set.Add(value);
        if (OperatingSystem.IsWindows() && value.Length >= 2 && value[1] == ':' && char.IsLetter(value[0]))
        {
            char toggled = char.IsUpper(value[0]) ? char.ToLowerInvariant(value[0]) : char.ToUpperInvariant(value[0]);
            set.Add(string.Concat(toggled.ToString(), value.AsSpan(1)));
        }
    }

    private static string TryResolveWindowsDiskCasing(string normPath)
    {
        if (string.IsNullOrEmpty(normPath))
            return normPath;

        try
        {
            var segments = new Stack<string>();
            string? current = normPath;
            int guard = 0;

            while (!string.IsNullOrEmpty(current) && guard++ < 32)
            {
                string? parent = Path.GetDirectoryName(current);
                string leaf = Path.GetFileName(current);
                if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(leaf))
                    break;

                string resolvedLeaf = leaf;
                if (leaf.IndexOfAny(['*', '?']) < 0 && Directory.Exists(parent))
                {
                    try
                    {
                        string? match = Directory.EnumerateFileSystemEntries(parent, leaf).FirstOrDefault();
                        if (!string.IsNullOrEmpty(match))
                        {
                            string actualName = Path.GetFileName(match);
                            if (!string.IsNullOrEmpty(actualName))
                                resolvedLeaf = actualName;
                        }
                    }
                    catch
                    {
                        // Игнорируем ограничения прав чтения родительского каталога
                    }
                }

                segments.Push(resolvedLeaf);
                current = parent;
            }

            if (string.IsNullOrEmpty(current))
                return normPath;

            if (current.Length >= 2 && current[1] == ':' && char.IsLetter(current[0]))
            {
                current = string.Concat(char.ToUpperInvariant(current[0]).ToString(), current.AsSpan(1));
            }

            string rebuilt = current;
            while (segments.Count > 0)
            {
                rebuilt = Path.Combine(rebuilt, segments.Pop());
            }

            return rebuilt.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return normPath;
        }
    }
}
