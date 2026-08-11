using System.Text.Json;

namespace LlamaAgent.Application.Dependencies;

public sealed record ResolvedNuGetAssembly(
    string PackageId,
    string PackageVersion,
    string Target,
    string AssetKind,
    string AssetPath,
    string FullPath);

public static class NuGetAssemblyResolver
{
    public static IReadOnlyList<ResolvedNuGetAssembly> Resolve(string projectAssetsJson)
    {
        if (!TryExtractAssetsDocument(projectAssetsJson, out var document))
        {
            return [];
        }

        using (document)
        {
            var root = document.RootElement;
            if (!root.TryGetProperty("packageFolders", out var packageFoldersNode)
                || packageFoldersNode.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("targets", out var targetsNode)
                || targetsNode.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var packageFolders = packageFoldersNode.EnumerateObject()
                .Select(property => NormalizeDirectory(property.Name))
                .Where(path => path is not null)
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (packageFolders.Length == 0)
            {
                return [];
            }

            var directPackageIds = ReadDirectPackageIds(root);
            var results = new List<ResolvedNuGetAssembly>();
            foreach (var target in targetsNode.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var library in target.Value.EnumerateObject())
                {
                    if (!TrySplitPackageKey(library.Name, out var packageId, out var packageVersion)
                        || library.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (var assetGroup in new[] { "compile", "runtime", "runtimeTargets" })
                    {
                        if (!library.Value.TryGetProperty(assetGroup, out var assets)
                            || assets.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        foreach (var asset in assets.EnumerateObject())
                        {
                            if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                                || asset.Name.EndsWith("/_._", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            foreach (var packageFolder in packageFolders)
                            {
                                var fullPath = BuildPackageAssetPath(
                                    packageFolder,
                                    packageId,
                                    packageVersion,
                                    asset.Name);
                                if (fullPath is null)
                                {
                                    continue;
                                }

                                results.Add(new ResolvedNuGetAssembly(
                                    packageId,
                                    packageVersion,
                                    target.Name,
                                    assetGroup,
                                    asset.Name.Replace('/', Path.DirectorySeparatorChar),
                                    fullPath));
                            }
                        }
                    }
                }
            }

            return results
                .DistinctBy(
                    result => result.FullPath,
                    StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(result => directPackageIds.Contains(result.PackageId))
                .ThenByDescending(AssemblyNameMatchesPackageId)
                .ThenByDescending(result => AssetKindRank(result.AssetKind))
                .ThenByDescending(result => TargetRank(result.Target))
                .ThenBy(result => result.PackageId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(result => result.FullPath, StringComparer.OrdinalIgnoreCase)
                .Take(500)
                .ToArray();
        }
    }

    private static HashSet<string> ReadDirectPackageIds(JsonElement root)
    {
        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("project", out var projectNode)
            && projectNode.ValueKind == JsonValueKind.Object
            && projectNode.TryGetProperty("frameworks", out var frameworksNode)
            && frameworksNode.ValueKind == JsonValueKind.Object)
        {
            foreach (var framework in frameworksNode.EnumerateObject())
            {
                if (framework.Value.ValueKind != JsonValueKind.Object
                    || !framework.Value.TryGetProperty("dependencies", out var dependenciesNode)
                    || dependenciesNode.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var dependency in dependenciesNode.EnumerateObject())
                {
                    packageIds.Add(dependency.Name);
                }
            }
        }

        if (root.TryGetProperty("projectFileDependencyGroups", out var dependencyGroupsNode)
            && dependencyGroupsNode.ValueKind == JsonValueKind.Object)
        {
            foreach (var group in dependencyGroupsNode.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var dependency in group.Value.EnumerateArray())
                {
                    if (dependency.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var value = dependency.GetString();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        continue;
                    }

                    var separator = value.IndexOf(' ');
                    packageIds.Add(separator > 0 ? value[..separator] : value);
                }
            }
        }

        return packageIds;
    }

    private static bool AssemblyNameMatchesPackageId(ResolvedNuGetAssembly assembly)
    {
        var assemblyName = Path.GetFileNameWithoutExtension(assembly.FullPath);
        return string.Equals(
            NormalizeIdentity(assemblyName),
            NormalizeIdentity(assembly.PackageId),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeIdentity(string value)
        => new(value.Where(char.IsLetterOrDigit).ToArray());

    public static bool TryExtractAssetsJson(string value, out string assetsJson)
    {
        assetsJson = string.Empty;
        if (!TryExtractAssetsDocument(value, out var document))
        {
            return false;
        }

        using (document)
        {
            assetsJson = document.RootElement.GetRawText();
            return true;
        }
    }

    private static bool TryExtractAssetsDocument(string value, out JsonDocument document)
    {
        document = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (TryParseAssetsRoot(value, out document))
        {
            return true;
        }

        try
        {
            using var wrapper = JsonDocument.Parse(value);
            foreach (var candidate in EnumerateStringValues(wrapper.RootElement))
            {
                if (TryParseAssetsRoot(candidate, out document))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }

        var targetsIndex = value.IndexOf("\"targets\"", StringComparison.OrdinalIgnoreCase);
        var packageFoldersIndex = value.IndexOf("\"packageFolders\"", StringComparison.OrdinalIgnoreCase);
        if (targetsIndex < 0 || packageFoldersIndex < 0)
        {
            return false;
        }

        var firstBrace = value.IndexOf('{');
        var lastBrace = value.LastIndexOf('}');
        return firstBrace >= 0
               && lastBrace > firstBrace
               && TryParseAssetsRoot(value[firstBrace..(lastBrace + 1)], out document);
    }

    private static bool TryParseAssetsRoot(string json, out JsonDocument document)
    {
        document = null!;
        try
        {
            var parsed = JsonDocument.Parse(json);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object
                && parsed.RootElement.TryGetProperty("targets", out var targets)
                && targets.ValueKind == JsonValueKind.Object
                && parsed.RootElement.TryGetProperty("packageFolders", out var folders)
                && folders.ValueKind == JsonValueKind.Object)
            {
                document = parsed;
                return true;
            }

            parsed.Dispose();
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateStringValues(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    foreach (var value in EnumerateStringValues(property.Value))
                    {
                        yield return value;
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var value in EnumerateStringValues(item))
                    {
                        yield return value;
                    }
                }
                break;
            case JsonValueKind.String:
                if (!string.IsNullOrWhiteSpace(element.GetString()))
                {
                    yield return element.GetString()!;
                }
                break;
        }
    }

    private static bool TrySplitPackageKey(
        string packageKey,
        out string packageId,
        out string packageVersion)
    {
        packageId = string.Empty;
        packageVersion = string.Empty;
        var separator = packageKey.LastIndexOf('/');
        if (separator <= 0 || separator >= packageKey.Length - 1)
        {
            return false;
        }

        packageId = packageKey[..separator];
        packageVersion = packageKey[(separator + 1)..];
        return packageId.Length > 0 && packageVersion.Length > 0;
    }

    private static string? BuildPackageAssetPath(
        string packageFolder,
        string packageId,
        string packageVersion,
        string assetPath)
    {
        try
        {
            var relative = assetPath.Replace('/', Path.DirectorySeparatorChar);
            return Path.GetFullPath(Path.Combine(
                packageFolder,
                packageId.ToLowerInvariant(),
                packageVersion.ToLowerInvariant(),
                relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? NormalizeDirectory(string value)
    {
        try
        {
            return Path.GetFullPath(value.Trim().Trim('"')).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static int AssetKindRank(string assetKind)
        => assetKind switch
        {
            "runtimeTargets" => 3,
            "runtime" => 2,
            "compile" => 1,
            _ => 0
        };

    private static int TargetRank(string target)
        => target.Contains("win-x64", StringComparison.OrdinalIgnoreCase) ? 3
            : target.Contains("win", StringComparison.OrdinalIgnoreCase) ? 2
            : 1;
}
