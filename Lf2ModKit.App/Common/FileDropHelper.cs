using System.IO;
using System.Windows;

namespace Lf2ModKit.App.Common;

public static class FileDropHelper
{
    public static bool HandleDragOver(
        DragEventArgs e,
        bool allowFiles = true,
        bool allowDirectories = false,
        params string[] allowedExtensions)
    {
        ArgumentNullException.ThrowIfNull(e);

        bool canDrop = TryGetDroppedPath(e, out _, out _, allowFiles, allowDirectories, allowedExtensions);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        return canDrop;
    }

    public static bool TryGetDroppedFile(
        DragEventArgs e,
        out string filePath,
        params string[] allowedExtensions)
    {
        if (TryGetDroppedPath(e, out var path, out var isDirectory, allowFiles: true, allowDirectories: false, allowedExtensions)
            && !isDirectory)
        {
            filePath = path;
            return true;
        }

        filePath = string.Empty;
        return false;
    }

    public static bool TryGetDroppedDirectory(DragEventArgs e, out string directoryPath)
    {
        if (TryGetDroppedPath(e, out var path, out var isDirectory, allowFiles: false, allowDirectories: true))
        {
            directoryPath = path;
            return true;
        }

        directoryPath = string.Empty;
        return false;
    }

    public static bool TryGetDroppedPath(
        DragEventArgs e,
        out string path,
        out bool isDirectory,
        bool allowFiles = true,
        bool allowDirectories = false,
        params string[] allowedExtensions)
    {
        ArgumentNullException.ThrowIfNull(e);

        path = string.Empty;
        isDirectory = false;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return false;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] items || items.Length == 0)
            return false;

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;

            if (allowDirectories && Directory.Exists(item))
            {
                path = item;
                isDirectory = true;
                return true;
            }

            if (allowFiles && File.Exists(item) && HasAllowedExtension(item, allowedExtensions))
            {
                path = item;
                isDirectory = false;
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> GetDroppedFiles(DragEventArgs e, params string[] allowedExtensions)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return Array.Empty<string>();

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] items || items.Length == 0)
            return Array.Empty<string>();

        var results = new List<string>(items.Length);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item)
                && File.Exists(item)
                && HasAllowedExtension(item, allowedExtensions))
            {
                results.Add(item);
            }
        }

        return results;
    }

    private static bool HasAllowedExtension(string filePath, string[] allowedExtensions)
    {
        if (allowedExtensions is null || allowedExtensions.Length == 0)
            return true;

        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
            return false;

        foreach (var allowed in allowedExtensions)
        {
            if (string.IsNullOrWhiteSpace(allowed))
                continue;

            var normalized = allowed.StartsWith('.') ? allowed : "." + allowed;
            if (string.Equals(ext, normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}