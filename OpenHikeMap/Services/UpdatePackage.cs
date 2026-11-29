using System.Text.Json;

namespace OpenHikeMap.Services;

public sealed record UpdatePackageFile(string Source, string Destination, string Sha256, string? PreviousSha256);

public static class UpdatePackage
{
    public static string SafePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidDataException("Invalid update package path.");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Update path escapes its directory.");
        for (var current = path; !current.Equals(fullRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Update paths cannot contain reparse points.");
        return path;
    }

    public static async Task<List<UpdatePackageFile>> PrepareAsync(string directory, string target, CancellationToken token)
    {
        var files = new List<UpdatePackageFile>(); var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, source);
            var destination = relative.Equals("OpenHikeMap.exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(target) : relative;
            if (!destinations.Add(destination)) throw new InvalidDataException("Duplicate update destination.");
            var installed = SafePath(Path.GetDirectoryName(target)!, destination);
            files.Add(new(relative, destination, await ApplicationUpdateService.HashAsync(SafePath(directory, relative), token),
                File.Exists(installed) ? await ApplicationUpdateService.HashAsync(installed, token) : null));
        }
        if (!files.Any(f => f.Source.Equals("OpenHikeMap.exe", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Missing application executable.");
        return files;
    }

    public static void StageHelper(string target, string helperDirectory)
    {
        Directory.CreateDirectory(helperDirectory);
        File.Copy(target, Path.Combine(helperDirectory, "OpenHikeMap.Update.exe"));
        var sourceDirectory = Path.GetDirectoryName(target)!;
        const string stem = "OpenHikeMap";
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { stem + ".dll", stem + ".deps.json", stem + ".runtimeconfig.json" };
        var deps = Path.Combine(sourceDirectory, stem + ".deps.json");
        if (!File.Exists(deps)) return; // A published single-file executable has no sidecars.
        using var document = JsonDocument.Parse(File.ReadAllText(deps));
        foreach (var framework in document.RootElement.GetProperty("targets").EnumerateObject())
        foreach (var library in framework.Value.EnumerateObject())
        foreach (var kind in new[] { "runtime", "native", "resources", "runtimeTargets" })
        {
            if (!library.Value.TryGetProperty(kind, out var assets)) continue;
            foreach (var asset in assets.EnumerateObject())
            {
                if (Path.GetFileName(asset.Name) == "_._") continue;
                var locale = kind == "resources" && asset.Value.TryGetProperty("locale", out var value) ? value.GetString() : null;
                var candidates = new[] { asset.Name.Replace('/', Path.DirectorySeparatorChar),
                    locale is null ? Path.GetFileName(asset.Name) : Path.Combine(locale, Path.GetFileName(asset.Name)) };
                var relative = candidates.FirstOrDefault(candidate => File.Exists(SafePath(sourceDirectory, candidate)));
                if (relative is not null) files.Add(relative);
            }
        }
        foreach (var relative in files)
        {
            var source = SafePath(sourceDirectory, relative); var destination = SafePath(helperDirectory, relative);
            if (!File.Exists(source)) throw new FileNotFoundException("Updater dependency is missing.", source);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!); File.Copy(source, destination);
        }
    }

    public static async Task ApplyAsync(string stage, UpdateJob job, CancellationToken token)
    {
        var files = job.Files ?? throw new InvalidDataException("Missing package manifest.");
        var root = Path.GetDirectoryName(job.Target)!; var package = Path.Combine(stage, "package"); var backup = Path.Combine(stage, "previous-files");
        // Validate and back up the complete old installation before replacing any file.
        foreach (var file in files)
        {
            if (!string.Equals(await ApplicationUpdateService.HashAsync(SafePath(package, file.Source), token), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Update package changed.");
            var destination = SafePath(root, file.Destination);
            if (file.PreviousSha256 is null)
            {
                if (File.Exists(destination)) throw new IOException("An unexpected file exists in the installation.");
            }
            else
            {
                if (!string.Equals(await ApplicationUpdateService.HashAsync(destination, token), file.PreviousSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The installed application files changed.");
                var saved = SafePath(backup, file.Destination); Directory.CreateDirectory(Path.GetDirectoryName(saved)!); File.Copy(destination, saved);
            }
        }
        File.Copy(job.Target, job.Backup);
        var applied = new List<UpdatePackageFile>();
        try
        {
            foreach (var file in files.OrderBy(f => f.Destination.Equals(Path.GetFileName(job.Target), StringComparison.OrdinalIgnoreCase)))
            {
                var destination = SafePath(root, file.Destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var temporary = destination + "." + job.Token + ".update";
                try
                {
                    await using (var input = File.OpenRead(SafePath(package, file.Source)))
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { await input.CopyToAsync(output, token); await output.FlushAsync(token); output.Flush(true); }
                    if (!string.Equals(await ApplicationUpdateService.HashAsync(temporary, token), file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Staged update checksum mismatch.");
                    File.Move(temporary, destination, overwrite: true); applied.Add(file);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        catch { await RollbackAsync(stage, job, applied); throw; }
    }

    public static async Task RollbackAsync(string stage, UpdateJob job, IEnumerable<UpdatePackageFile>? installed = null)
    {
        foreach (var file in (installed ?? job.Files ?? []).Reverse())
        {
            var target = SafePath(Path.GetDirectoryName(job.Target)!, file.Destination);
            if (!File.Exists(target) || !string.Equals(await ApplicationUpdateService.HashAsync(target), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Cannot overwrite application files modified after the update.");
            if (file.PreviousSha256 is null) File.Delete(target);
            else
            {
                var previous = SafePath(Path.Combine(stage, "previous-files"), file.Destination);
                if (!string.Equals(await ApplicationUpdateService.HashAsync(previous), file.PreviousSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Previous dependency checksum mismatch.");
                var temporary = target + "." + job.Token + ".restore";
                try { File.Copy(previous, temporary); File.Move(temporary, target, overwrite: true); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
    }
}
