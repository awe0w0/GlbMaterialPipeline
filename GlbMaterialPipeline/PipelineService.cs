using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlbMaterialPipeline;

public static class PipelineService
{
    public const string JsonBeginMarker = "__PIPELINE_JSON_BEGIN__";
    public const string JsonEndMarker = "__PIPELINE_JSON_END__";

    private static readonly string[] TextureExtensions =
    [
        ".png",
        ".jpg",
        ".jpeg",
        ".tga",
        ".bmp",
        ".tif",
        ".tiff",
        ".exr",
        ".hdr",
        ".webp",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly ConcurrentDictionary<string, Dictionary<string, List<string>>> WorkspaceJsonIndexCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim BlenderWorkerGate = new(1, 1);
    private static BlenderWorkerState? _blenderWorker;

    private sealed class BlenderWorkerState
    {
        public required string BlenderPath { get; init; }
        public required string WorkerDirectory { get; init; }
        public required string ScriptPath { get; init; }
        public required int Port { get; init; }
        public required Process Process { get; init; }
    }

    private sealed class UeRemoteExecutionSettings
    {
        public required string PythonPath { get; init; }
        public required string RemoteExecutionPath { get; init; }
        public required string EditorPath { get; init; }
    }

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlbMaterialPipeline");

    public static string ConfigPath => Path.Combine(ConfigDirectory, "ui_config.json");

    public static AppConfig LoadConfig()
    {
        if (!File.Exists(ConfigPath))
        {
            return new AppConfig();
        }

        return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath, Utf8NoBom), JsonOptions) ?? new AppConfig();
    }

    public static void SaveConfig(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, JsonOptions), Utf8NoBom);
    }

    public static string? FindWorkspaceRoot(string glbPath)
    {
        var fullPath = Path.GetFullPath(glbPath);
        var parts = fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var index = 0; index < parts.Length; index++)
        {
            if (string.Equals(parts[index], "Content", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(parts.Take(index).ToArray());
            }
        }

        return null;
    }

    public static OutputPaths BuildOutputPaths(string glbPath)
    {
        var sourceFullPath = Path.GetFullPath(glbPath);
        var sourceDirectory = Path.GetDirectoryName(sourceFullPath) ?? throw new InvalidOperationException("GLB 路径缺少目录。");
        var fileStem = Path.GetFileNameWithoutExtension(sourceFullPath);
        return new OutputPaths
        {
            SourceDirectory = sourceDirectory,
            MaterializedBlendPath = Path.Combine(sourceDirectory, $"{fileStem}_materialized.blend"),
            MaterializedGlbPath = Path.Combine(sourceDirectory, $"{fileStem}_materialized.glb"),
            ReportPath = Path.Combine(sourceDirectory, $"{fileStem}_materialize_report.json"),
        };
    }

    public static string DerivePackagePath(string glbPath, string? workspaceRoot = null)
    {
        var resolvedGlb = Path.GetFullPath(glbPath);
        workspaceRoot ??= FindWorkspaceRoot(resolvedGlb);
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return "/Game";
        }

        var contentRoot = Path.Combine(Path.GetFullPath(workspaceRoot), "Content");
        if (!resolvedGlb.StartsWith(contentRoot, StringComparison.OrdinalIgnoreCase))
        {
            return "/Game";
        }

        var relativeDirectory = Path.GetRelativePath(contentRoot, Path.GetDirectoryName(resolvedGlb)!);
        if (string.IsNullOrWhiteSpace(relativeDirectory) || relativeDirectory == ".")
        {
            return "/Game";
        }

        return "/Game/" + relativeDirectory.Replace('\\', '/');
    }

    public static IReadOnlyList<string> DiscoverGlbFiles(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return [];
        }

        return Directory.EnumerateFiles(folderPath, "*.glb", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static GlbListItem CreateGlbItem(string glbPath, string? workspaceRoot = null)
    {
        var fullPath = Path.GetFullPath(glbPath);
        workspaceRoot ??= FindWorkspaceRoot(fullPath) ?? string.Empty;
        return new GlbListItem
        {
            SourcePath = fullPath,
            WorkspaceRoot = workspaceRoot,
            UePackagePath = DerivePackagePath(fullPath, workspaceRoot),
            OutputPaths = BuildOutputPaths(fullPath),
        };
    }

    public static EnvironmentInfo CheckEnvironment(
        string? glbPath,
        string? workspaceRoot,
        string? blenderPath,
        string? ueProjectPath,
        string? ueEditorPath)
    {
        var environment = new EnvironmentInfo();
        workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) && !string.IsNullOrWhiteSpace(glbPath)
            ? FindWorkspaceRoot(glbPath)
            : workspaceRoot;

        var resolvedBlender = DetectBlenderPath(blenderPath);
        if (!string.IsNullOrWhiteSpace(resolvedBlender))
        {
            environment.BlenderPath = resolvedBlender;
            environment.BlenderVersion = ReadBlenderVersion(resolvedBlender);
        }
        else
        {
            environment.Issues.Add("未找到 Blender 可执行文件。");
        }

        var blenderProcess = GetRunningProcessInfo("blender");
        if (blenderProcess is not null)
        {
            environment.BlenderRunning = true;
            environment.BlenderWindow = blenderProcess.MainWindowTitle;
        }

        if (!string.IsNullOrWhiteSpace(ueProjectPath) && File.Exists(ueProjectPath))
        {
            environment.UeProjectPath = Path.GetFullPath(ueProjectPath);
            environment.EngineAssociation = ReadEngineAssociation(environment.UeProjectPath);
            environment.PythonPluginEnabled = IsPythonPluginEnabled(environment.UeProjectPath);
            if (!environment.PythonPluginEnabled)
            {
                environment.Issues.Add("UE 工程未启用 PythonScriptPlugin。");
            }

            var resolvedEditor = DetectUeEditorPath(environment.UeProjectPath, ueEditorPath);
            environment.UeEditorPath = resolvedEditor.EditorPath;
            environment.UeCmdPath = resolvedEditor.CommandletPath;
            if (string.IsNullOrWhiteSpace(environment.UeEditorPath))
            {
                environment.Issues.Add("未找到 UnrealEditor.exe。");
            }

            if (string.IsNullOrWhiteSpace(environment.UeCmdPath))
            {
                environment.Issues.Add("未找到 UnrealEditor-Cmd.exe。");
            }
        }
        else
        {
            environment.Issues.Add("UE 工程路径无效。");
        }

        var ueProcess = GetRunningProcessInfo("UnrealEditor");
        if (ueProcess is not null)
        {
            environment.UeRunning = true;
            environment.UeWindow = ueProcess.MainWindowTitle;
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && !Directory.Exists(workspaceRoot))
        {
            environment.Issues.Add("工作区根目录不存在。");
        }

        return environment;
    }

    public static void StartBlender(string blenderPath, string? blendPath = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = blenderPath,
            UseShellExecute = true,
        };
        if (!string.IsNullOrWhiteSpace(blendPath) && File.Exists(blendPath))
        {
            psi.ArgumentList.Add(blendPath);
        }

        Process.Start(psi);
    }

    public static void StartUe(string ueEditorPath, string ueProjectPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ueEditorPath,
            UseShellExecute = true,
        };
        psi.ArgumentList.Add(ueProjectPath);
        Process.Start(psi);
    }

    public static async Task<ValidationReport> ValidateMaterialChainAsync(
        GlbListItem item,
        string blenderPath,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(item.SourcePath))
        {
            throw new FileNotFoundException("GLB file does not exist.", item.SourcePath);
        }

        if (string.IsNullOrWhiteSpace(item.WorkspaceRoot) || !Directory.Exists(item.WorkspaceRoot))
        {
            throw new InvalidOperationException("Unable to resolve a valid workspace root.");
        }

        var slotReport = await InspectMaterialSlotsAsync(blenderPath, item.SourcePath, log, cancellationToken);
        return await BuildValidationReportAsync(
            item,
            slotReport,
            GetWorkspaceJsonIndex(item.WorkspaceRoot),
            null,
            cancellationToken);
    }

    public static async Task<ValidationReport> ValidateCurrentGlbAsync(
        GlbListItem item,
        string blenderPath,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(item.SourcePath))
        {
            throw new FileNotFoundException("GLB file does not exist.", item.SourcePath);
        }

        if (string.IsNullOrWhiteSpace(item.WorkspaceRoot) || !Directory.Exists(item.WorkspaceRoot))
        {
            throw new InvalidOperationException("Unable to resolve a valid workspace root.");
        }

        var slotReport = await InspectMaterialSlotsAsync(blenderPath, item.SourcePath, log, cancellationToken);
        var focusedIndex = BuildFocusedJsonIndex(item.SourcePath, item.WorkspaceRoot);
        return await BuildValidationReportAsync(
            item,
            slotReport,
            focusedIndex,
            materialName =>
            {
                GetWorkspaceJsonIndex(item.WorkspaceRoot).TryGetValue(materialName, out var candidates);
                return candidates;
            },
            cancellationToken);
    }

    private static async Task<ValidationReport> ValidateMaterialChainLegacyAsync(
        GlbListItem item,
        string blenderPath,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(item.SourcePath))
        {
            throw new FileNotFoundException("GLB 文件不存在。", item.SourcePath);
        }

        if (string.IsNullOrWhiteSpace(item.WorkspaceRoot) || !Directory.Exists(item.WorkspaceRoot))
        {
            throw new InvalidOperationException("无法推导有效的工作区根目录。");
        }

        var slotReport = await InspectMaterialSlotsAsync(blenderPath, item.SourcePath, log, cancellationToken);
        var jsonIndex = BuildJsonIndex(item.WorkspaceRoot);
        var report = new ValidationReport
        {
            GlbPath = item.SourcePath,
            WorkspaceRoot = item.WorkspaceRoot,
            MeshCount = slotReport.MeshCount,
        };

        foreach (var material in slotReport.Materials)
        {
            jsonIndex.TryGetValue(material.Name, out var candidates);
            string? selectedJson = null;
            if (candidates is { Count: > 0 })
            {
                selectedJson = ChooseBestJson(item.SourcePath, candidates);
                if (candidates.Count > 1)
                {
                    report.Warnings.Add($"材质 {material.Name} 命中 {candidates.Count} 个 JSON，已选 {selectedJson}。");
                }
            }
            else
            {
                report.MissingJson.Add(material.Name);
                report.Warnings.Add($"材质 {material.Name} 没有匹配到 JSON，后续会保留 GLB 原材质并继续处理。");
            }

            var materialEntry = new ValidationMaterialItem
            {
                Name = material.Name,
                Objects = material.Objects,
                JsonPath = selectedJson,
            };

            if (!string.IsNullOrWhiteSpace(selectedJson))
            {
                JsonDocument? jsonDocument = null;
                try
                {
                    jsonDocument = JsonDocument.Parse(await File.ReadAllTextAsync(selectedJson, cancellationToken));
                    if (jsonDocument.RootElement.TryGetProperty("Textures", out var texturesElement)
                        && texturesElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in texturesElement.EnumerateObject())
                        {
                            if (property.Value.ValueKind != JsonValueKind.String)
                            {
                                continue;
                            }

                            var reference = property.Value.GetString() ?? string.Empty;
                            var resolvedPath = ResolveTextureReference(item.WorkspaceRoot, selectedJson, reference);
                            materialEntry.Textures.Add(new TextureReferenceItem
                            {
                                Key = property.Name,
                                Reference = reference,
                                ResolvedPath = resolvedPath,
                            });

                            if (resolvedPath is null)
                            {
                                report.MissingTextures.Add(new MissingTextureItem
                                {
                                    Material = material.Name,
                                    JsonPath = selectedJson,
                                    Key = property.Name,
                                    Reference = reference,
                                });
                                report.Warnings.Add($"材质 {material.Name} 的贴图 {property.Name} 未找到：{reference}，后续会跳过该贴图输入并继续处理。");
                            }
                        }
                    }
                }
                catch (JsonException exception)
                {
                    report.Warnings.Add($"材质 {material.Name} 的 JSON 无法解析，后续会保留 GLB 原材质并继续处理：{selectedJson}；{exception.Message}");
                    materialEntry.JsonPath = null;
                }
                finally
                {
                    jsonDocument?.Dispose();
                }
            }

            report.Materials.Add(materialEntry);
        }

        report.Complete = report.Materials.Count > 0
            && report.MissingJson.Count == 0
            && report.MissingTextures.Count == 0;
        return report;
    }

    public static async Task<MaterializeResult> MaterializeAsync(
        GlbListItem item,
        string blenderPath,
        ValidationReport validationReport,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        if (!validationReport.Complete)
        {
            log?.Invoke($"警告：材质资源链不完整，仍继续材质化。缺 JSON={validationReport.MissingJson.Count}，缺贴图={validationReport.MissingTextures.Count}。");
            foreach (var warning in validationReport.Warnings)
            {
                log?.Invoke($"警告：{warning}");
            }
        }

        var materialMap = validationReport.Materials
            .Where(entry => !string.IsNullOrWhiteSpace(entry.JsonPath))
            .ToDictionary(entry => entry.Name, entry => entry.JsonPath!, StringComparer.OrdinalIgnoreCase);
        if (materialMap.Count == 0)
        {
            log?.Invoke("警告：没有可用的材质 JSON 映射，将仅重导出 GLB 原始材质。");
        }

        var arguments = new
        {
            glbPath = item.SourcePath,
            workspaceRoot = item.WorkspaceRoot,
            outputBlend = item.OutputPaths.MaterializedBlendPath,
            exportGlb = item.OutputPaths.MaterializedGlbPath,
            reportPath = item.OutputPaths.ReportPath,
            materialJsonMap = materialMap,
        };

        var blendBackupPath = item.OutputPaths.MaterializedBlendPath + "1";
        if (File.Exists(blendBackupPath))
        {
            File.Delete(blendBackupPath);
        }

        var tempRoot = Directory.CreateTempSubdirectory("glb_materialize_");
        try
        {
            var argsPath = Path.Combine(tempRoot.FullName, "args.json");
            var scriptPath = Path.Combine(tempRoot.FullName, "apply_materials.py");
            await File.WriteAllTextAsync(argsPath, JsonSerializer.Serialize(arguments, JsonOptions), Utf8NoBom, cancellationToken);
            await File.WriteAllTextAsync(scriptPath, BuildBlenderMaterialScript(), Utf8NoBom, cancellationToken);

            var output = await RunBlenderScriptAsync(
                blenderPath,
                await File.ReadAllTextAsync(scriptPath, Utf8NoBom, cancellationToken),
                [argsPath],
                log,
                cancellationToken);

            var payload = ExtractMarkedJson(output);
            if (payload.TryGetProperty("error", out var errorElement))
            {
                throw new InvalidOperationException(payload.GetProperty("traceback").GetString() ?? errorElement.GetString());
            }

            var result = JsonSerializer.Deserialize<MaterializeResult>(payload.GetRawText(), JsonOptions)
                ?? throw new InvalidOperationException("无法解析 Blender 材质化结果。");
            result.OutputDirectory = item.OutputPaths.SourceDirectory;
            return result;
        }
        finally
        {
            TryDeleteDirectory(tempRoot.FullName);
        }
    }

    public static async Task<ImportResult> ImportToUeAsync(
        GlbListItem item,
        MaterializeResult materialized,
        string ueProjectPath,
        string ueCmdPath,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        log?.Invoke($"Using commandlet import for {item.SourcePath}");
        return await ImportToUeLegacyAsync(
            item,
            materialized,
            ueProjectPath,
            ueCmdPath,
            log,
            cancellationToken);
    }

    private static async Task<ImportResult> ImportToUeLegacyAsync(
        GlbListItem item,
        MaterializeResult materialized,
        string ueProjectPath,
        string ueCmdPath,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        if (IsMatchingUeProjectRunning(ueProjectPath))
        {
            throw new InvalidOperationException("检测到 UnrealEditor 正在运行。为避免工程锁冲突，请先关闭编辑器再执行无头导入。");
        }

        var scriptContent = BuildUeImportScript(
            materialized.ExportGlb,
            item.UePackagePath,
            Path.GetFileNameWithoutExtension(materialized.ExportGlb),
            Path.GetFileNameWithoutExtension(item.SourcePath),
            materialized.Materials);
        var tempRoot = Directory.CreateTempSubdirectory("ue_glb_import_");
        try
        {
            var scriptPath = Path.Combine(tempRoot.FullName, "import_glb_to_ue.py");
            await File.WriteAllTextAsync(scriptPath, scriptContent, Utf8NoBom, cancellationToken);

            var output = await RunProcessAsync(
                ueCmdPath,
                $"\"{ueProjectPath}\" \"-ExecutePythonScript={scriptPath}\" -unattended -nop4 -nosplash -stdout -FullStdOutLogOutput -NullRHI",
                log,
                cancellationToken,
                Path.GetDirectoryName(ueProjectPath));

            var payload = ExtractMarkedJson(output);
            if (payload.TryGetProperty("error", out var errorElement))
            {
                throw new InvalidOperationException(payload.GetProperty("traceback").GetString() ?? errorElement.GetString());
            }

            return JsonSerializer.Deserialize<ImportResult>(payload.GetRawText(), JsonOptions)
                ?? throw new InvalidOperationException("无法解析 UE 导入结果。");
        }
        finally
        {
            TryDeleteDirectory(tempRoot.FullName);
        }
    }

    public static async Task<MaterialSlotReport> InspectMaterialSlotsAsync(
        string blenderPath,
        string glbPath,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        var tempRoot = Directory.CreateTempSubdirectory("glb_slot_scan_");
        try
        {
            var scriptPath = Path.Combine(tempRoot.FullName, "scan_materials.py");
            await File.WriteAllTextAsync(scriptPath, BuildMaterialSlotScript(), Utf8NoBom, cancellationToken);
            var output = await RunBlenderScriptAsync(
                blenderPath,
                await File.ReadAllTextAsync(scriptPath, Utf8NoBom, cancellationToken),
                [Path.GetFullPath(glbPath)],
                log,
                cancellationToken);
            var payload = ExtractMarkedJson(output);
            if (payload.TryGetProperty("error", out var errorElement))
            {
                throw new InvalidOperationException(payload.GetProperty("traceback").GetString() ?? errorElement.GetString());
            }

            return JsonSerializer.Deserialize<MaterialSlotReport>(payload.GetRawText(), JsonOptions)
                ?? throw new InvalidOperationException("无法解析材质槽扫描结果。");
        }
        finally
        {
            TryDeleteDirectory(tempRoot.FullName);
        }
    }

    private static async Task<ValidationReport> BuildValidationReportAsync(
        GlbListItem item,
        MaterialSlotReport slotReport,
        Dictionary<string, List<string>> primaryIndex,
        Func<string, List<string>?>? fallbackResolver,
        CancellationToken cancellationToken)
    {
        var report = new ValidationReport
        {
            GlbPath = item.SourcePath,
            WorkspaceRoot = item.WorkspaceRoot,
            MeshCount = slotReport.MeshCount,
        };

        foreach (var material in slotReport.Materials)
        {
            primaryIndex.TryGetValue(material.Name, out var candidates);
            candidates ??= fallbackResolver?.Invoke(material.Name);

            string? selectedJson = null;
            if (candidates is { Count: > 0 })
            {
                selectedJson = ChooseBestJson(item.SourcePath, candidates);
                if (candidates.Count > 1)
                {
                    report.Warnings.Add($"Material {material.Name} matched {candidates.Count} JSON files; selected {selectedJson}.");
                }
            }
            else
            {
                report.MissingJson.Add(material.Name);
                report.Warnings.Add($"Material {material.Name} has no matching JSON; pipeline will keep the original GLB material and continue.");
            }

            var materialEntry = new ValidationMaterialItem
            {
                Name = material.Name,
                Objects = material.Objects,
                JsonPath = selectedJson,
            };

            if (!string.IsNullOrWhiteSpace(selectedJson))
            {
                JsonDocument? jsonDocument = null;
                try
                {
                    jsonDocument = JsonDocument.Parse(await File.ReadAllTextAsync(selectedJson, cancellationToken));
                    if (jsonDocument.RootElement.TryGetProperty("Textures", out var texturesElement)
                        && texturesElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in texturesElement.EnumerateObject())
                        {
                            if (property.Value.ValueKind != JsonValueKind.String)
                            {
                                continue;
                            }

                            var reference = property.Value.GetString() ?? string.Empty;
                            var resolvedPath = ResolveTextureReference(item.WorkspaceRoot, selectedJson, reference);
                            materialEntry.Textures.Add(new TextureReferenceItem
                            {
                                Key = property.Name,
                                Reference = reference,
                                ResolvedPath = resolvedPath,
                            });

                            if (resolvedPath is null)
                            {
                                report.MissingTextures.Add(new MissingTextureItem
                                {
                                    Material = material.Name,
                                    JsonPath = selectedJson,
                                    Key = property.Name,
                                    Reference = reference,
                                });
                                report.Warnings.Add($"Material {material.Name} texture {property.Name} is missing: {reference}. The pipeline will skip that texture input and continue.");
                            }
                        }
                    }
                }
                catch (JsonException exception)
                {
                    report.Warnings.Add($"Material {material.Name} JSON could not be parsed, original GLB material will be kept: {selectedJson}. {exception.Message}");
                    materialEntry.JsonPath = null;
                }
            }

            report.Materials.Add(materialEntry);
        }

        report.Complete = report.Materials.Count > 0
            && report.MissingJson.Count == 0
            && report.MissingTextures.Count == 0;
        return report;
    }

    private static Dictionary<string, List<string>> GetWorkspaceJsonIndex(string workspaceRoot) =>
        WorkspaceJsonIndexCache.GetOrAdd(
            Path.GetFullPath(workspaceRoot),
            static root => BuildJsonIndex(root));

    private static Dictionary<string, List<string>> BuildJsonIndex(string workspaceRoot)
    {
        var contentRoot = Path.Combine(workspaceRoot, "Content");
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(contentRoot))
        {
            return index;
        }

        foreach (var path in Directory.EnumerateFiles(contentRoot, "*.json", SearchOption.AllDirectories))
        {
            AddJsonIndexEntry(index, path);
        }

        return index;
    }

    private static Dictionary<string, List<string>> BuildFocusedJsonIndex(string glbPath, string workspaceRoot)
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var glbDirectory = Path.GetDirectoryName(Path.GetFullPath(glbPath));
        if (string.IsNullOrWhiteSpace(glbDirectory) || !Directory.Exists(glbDirectory))
        {
            return index;
        }

        foreach (var path in Directory.EnumerateFiles(glbDirectory, "*.json", SearchOption.AllDirectories))
        {
            AddJsonIndexEntry(index, path);
        }

        var contentRoot = Path.Combine(Path.GetFullPath(workspaceRoot), "Content");
        var current = new DirectoryInfo(glbDirectory);
        while (current is not null)
        {
            foreach (var path in Directory.EnumerateFiles(current.FullName, "*.json", SearchOption.TopDirectoryOnly))
            {
                AddJsonIndexEntry(index, path);
            }

            if (string.Equals(current.FullName, contentRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = current.Parent;
        }

        return index;
    }

    private static void AddJsonIndexEntry(Dictionary<string, List<string>> index, string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (!index.TryGetValue(stem, out var list))
        {
            list = [];
            index[stem] = list;
        }

        if (!list.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(path);
        }
    }

    private static string ChooseBestJson(string glbPath, List<string> candidates)
    {
        var glbParts = Path.GetDirectoryName(Path.GetFullPath(glbPath))!
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Select(part => part.ToLowerInvariant())
            .ToArray();

        return candidates
            .Select(candidate =>
            {
                var parts = candidate.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Select(part => part.ToLowerInvariant())
                    .ToArray();
                var prefix = 0;
                while (prefix < glbParts.Length && prefix < parts.Length && glbParts[prefix] == parts[prefix])
                {
                    prefix++;
                }

                var overlap = glbParts.Intersect(parts).Count();
                return new { Candidate = candidate, Prefix = prefix, Overlap = overlap, Depth = parts.Length };
            })
            .OrderByDescending(entry => entry.Prefix)
            .ThenByDescending(entry => entry.Overlap)
            .ThenBy(entry => entry.Depth)
            .ThenBy(entry => entry.Candidate, StringComparer.OrdinalIgnoreCase)
            .First()
            .Candidate;
    }

    private static string? ResolveTextureReference(string workspaceRoot, string jsonPath, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        if (reference.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = reference.Split('.', 2)[0]["/Game/".Length..];
            var basePath = Path.Combine(workspaceRoot, "Content", relative.Replace('/', Path.DirectorySeparatorChar));
            foreach (var extension in TextureExtensions)
            {
                var candidate = Path.ChangeExtension(basePath, extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        if (Path.IsPathRooted(reference) && File.Exists(reference))
        {
            return reference;
        }

        var relativeCandidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(jsonPath)!, reference));
        return File.Exists(relativeCandidate) ? relativeCandidate : null;
    }

    private static string? DetectBlenderPath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var process = GetRunningProcessInfo("blender");
        if (!string.IsNullOrWhiteSpace(process?.FileName) && File.Exists(process.FileName))
        {
            return process.FileName;
        }

        var candidates = new[]
        {
            @"D:\blender\blender.exe",
            @"C:\Program Files\Blender Foundation\Blender 5.0\blender.exe",
            @"C:\Program Files\Blender Foundation\Blender 4.4\blender.exe",
            @"C:\Program Files\Blender Foundation\Blender 4.3\blender.exe",
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var foundationRoot = @"C:\Program Files\Blender Foundation";
        if (Directory.Exists(foundationRoot))
        {
            return Directory.EnumerateFiles(foundationRoot, "blender.exe", SearchOption.AllDirectories)
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        return null;
    }

    private static string? ReadBlenderVersion(string blenderPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = blenderPath,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var line = process.StandardOutput.ReadLine();
            process.WaitForExit(5000);
            return string.IsNullOrWhiteSpace(line) ? null : line.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadEngineAssociation(string uprojectPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(uprojectPath, Utf8NoBom));
        return document.RootElement.TryGetProperty("EngineAssociation", out var association)
            ? association.GetString()
            : null;
    }

    private static bool IsPythonPluginEnabled(string uprojectPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(uprojectPath, Utf8NoBom));
        if (!document.RootElement.TryGetProperty("Plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var plugin in plugins.EnumerateArray())
        {
            if (plugin.TryGetProperty("Name", out var name)
                && string.Equals(name.GetString(), "PythonScriptPlugin", StringComparison.OrdinalIgnoreCase)
                && plugin.TryGetProperty("Enabled", out var enabled)
                && enabled.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private static (string? EditorPath, string? CommandletPath) DetectUeEditorPath(string uprojectPath, string? configuredEditorPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredEditorPath) && File.Exists(configuredEditorPath))
        {
            var cmd = Path.Combine(Path.GetDirectoryName(configuredEditorPath)!, "UnrealEditor-Cmd.exe");
            return (Path.GetFullPath(configuredEditorPath), File.Exists(cmd) ? cmd : null);
        }

        var process = GetRunningProcessInfo("UnrealEditor");
        if (!string.IsNullOrWhiteSpace(process?.FileName) && File.Exists(process.FileName))
        {
            var cmd = Path.Combine(Path.GetDirectoryName(process.FileName)!, "UnrealEditor-Cmd.exe");
            return (process.FileName, File.Exists(cmd) ? cmd : null);
        }

        var association = ReadEngineAssociation(uprojectPath);
        if (string.IsNullOrWhiteSpace(association))
        {
            return (null, null);
        }

        using var engineKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\EpicGames\Unreal Engine\{association}");
        var installDirectory = engineKey?.GetValue("InstalledDirectory") as string;
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return (null, null);
        }

        var editorPath = Path.Combine(installDirectory, "Engine", "Binaries", "Win64", "UnrealEditor.exe");
        var cmdPath = Path.Combine(installDirectory, "Engine", "Binaries", "Win64", "UnrealEditor-Cmd.exe");
        return (File.Exists(editorPath) ? editorPath : null, File.Exists(cmdPath) ? cmdPath : null);
    }

    private static ProcessInfo? GetRunningProcessInfo(string processName)
        => EnumerateRunningProcessInfo(processName).FirstOrDefault();

    private static bool IsMatchingUeProjectRunning(string ueProjectPath)
    {
        var projectName = Path.GetFileNameWithoutExtension(ueProjectPath);
        if (string.IsNullOrWhiteSpace(projectName))
        {
            return false;
        }

        return EnumerateRunningProcessInfo("UnrealEditor")
            .Any(info => !string.IsNullOrWhiteSpace(info.MainWindowTitle)
                && info.MainWindowTitle.Contains(projectName, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<ProcessInfo> EnumerateRunningProcessInfo(string processName)
    {
        try
        {
            var processes = new List<ProcessInfo>();
            foreach (var process in Process.GetProcessesByName(processName))
            {
                string? fileName = null;
                try
                {
                    fileName = process.MainModule?.FileName;
                }
                catch
                {
                }

                processes.Add(new ProcessInfo(fileName, process.MainWindowTitle));
            }

            return processes;
        }
        catch
        {
            return [];
        }
    }

    private static async Task<string> RunBlenderScriptAsync(
        string blenderPath,
        string scriptContent,
        IReadOnlyList<string> scriptArgs,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var worker = await EnsureBlenderWorkerAsync(blenderPath, log, cancellationToken);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, worker.Port, cancellationToken);
        await using var stream = client.GetStream();

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            script = scriptContent,
            args = scriptArgs,
        }, JsonOptions);

        await stream.WriteAsync(BitConverter.GetBytes(payload.Length), cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);

        var lengthBuffer = new byte[sizeof(int)];
        await ReadExactAsync(stream, lengthBuffer, cancellationToken);
        var responseLength = BitConverter.ToInt32(lengthBuffer, 0);
        var responseBuffer = new byte[responseLength];
        await ReadExactAsync(stream, responseBuffer, cancellationToken);

        using var document = JsonDocument.Parse(responseBuffer);
        var root = document.RootElement;
        var output = root.TryGetProperty("output", out var outputElement)
            ? outputElement.GetString() ?? string.Empty
            : string.Empty;

        if (root.TryGetProperty("log", out var logElement) && logElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in logElement.EnumerateArray())
            {
                var text = line.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    log?.Invoke(text);
                }
            }
        }

        if (root.TryGetProperty("success", out var successElement) && successElement.ValueKind == JsonValueKind.True)
        {
            return output;
        }

        throw new InvalidOperationException(string.IsNullOrWhiteSpace(output)
            ? "Blender worker execution failed."
            : output);
    }

    private static async Task<BlenderWorkerState> EnsureBlenderWorkerAsync(
        string blenderPath,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var resolvedBlenderPath = DetectBlenderPath(blenderPath)
            ?? throw new FileNotFoundException("Unable to locate Blender executable.", blenderPath);

        await BlenderWorkerGate.WaitAsync(cancellationToken);
        try
        {
            if (_blenderWorker is not null
                && !_blenderWorker.Process.HasExited
                && string.Equals(_blenderWorker.BlenderPath, resolvedBlenderPath, StringComparison.OrdinalIgnoreCase))
            {
                return _blenderWorker;
            }

            var tempRoot = Directory.CreateTempSubdirectory("glb_blender_worker_");
            var scriptPath = Path.Combine(tempRoot.FullName, "worker.py");
            await File.WriteAllTextAsync(scriptPath, BuildBlenderWorkerScript(), Utf8NoBom, cancellationToken);

            var port = GetFreeTcpPort();
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = resolvedBlenderPath,
                    Arguments = $"--background --factory-startup --python \"{scriptPath}\" -- \"{port}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
                EnableRaisingEvents = true,
            };

            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (!string.IsNullOrWhiteSpace(eventArgs.Data))
                {
                    log?.Invoke(eventArgs.Data);
                }
            };
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (!string.IsNullOrWhiteSpace(eventArgs.Data))
                {
                    log?.Invoke(eventArgs.Data);
                }
            };

            if (!process.Start())
            {
                throw new InvalidOperationException("Unable to start Blender worker.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await WaitForTcpPortAsync(port, process, cancellationToken);
            _blenderWorker = new BlenderWorkerState
            {
                BlenderPath = resolvedBlenderPath,
                WorkerDirectory = tempRoot.FullName,
                ScriptPath = scriptPath,
                Port = port,
                Process = process,
            };
            return _blenderWorker;
        }
        finally
        {
            BlenderWorkerGate.Release();
        }
    }

    private static async Task WaitForTcpPortAsync(int port, Process process, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                throw new InvalidOperationException($"Blender worker exited unexpectedly with code {process.ExitCode}.");
            }

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(250, cancellationToken);
            }
        }

        throw new TimeoutException("Timed out while waiting for Blender worker to become ready.");
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("The remote side closed the connection unexpectedly.");
            }

            offset += read;
        }
    }

    private static UeRemoteExecutionSettings ResolveUeRemoteExecutionSettings(string ueProjectPath, string ueCmdPath)
    {
        var editorPath = Path.Combine(Path.GetDirectoryName(ueCmdPath)!, "UnrealEditor.exe");
        var engineDirectory = Directory.GetParent(Directory.GetParent(Path.GetDirectoryName(ueCmdPath)!)!.FullName)!.FullName;
        var pythonPath = Path.Combine(engineDirectory, "Binaries", "ThirdParty", "Python3", "Win64", "python.exe");
        var remoteExecutionPath = Path.Combine(engineDirectory, "Plugins", "Experimental", "PythonScriptPlugin", "Content", "Python", "remote_execution.py");

        if (!File.Exists(editorPath))
        {
            throw new FileNotFoundException("Unable to locate UnrealEditor.exe.", editorPath);
        }

        if (!File.Exists(pythonPath))
        {
            throw new FileNotFoundException("Unable to locate UE bundled python.exe.", pythonPath);
        }

        if (!File.Exists(remoteExecutionPath))
        {
            throw new FileNotFoundException("Unable to locate UE remote_execution.py.", remoteExecutionPath);
        }

        return new UeRemoteExecutionSettings
        {
            PythonPath = pythonPath,
            RemoteExecutionPath = remoteExecutionPath,
            EditorPath = editorPath,
        };
    }

    private static async Task<string> RunUeRemoteScriptAsync(
        string ueProjectPath,
        UeRemoteExecutionSettings settings,
        string commandScriptPath,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var tempRoot = Directory.CreateTempSubdirectory("ue_remote_exec_");
        try
        {
            var clientScriptPath = Path.Combine(tempRoot.FullName, "ue_remote_client.py");
            await File.WriteAllTextAsync(clientScriptPath, BuildUeRemoteClientScript(), Utf8NoBom, cancellationToken);

            var targetProjectRoot = Path.GetDirectoryName(Path.GetFullPath(ueProjectPath))
                ?? throw new InvalidOperationException("Unable to resolve UE project directory.");

            var output = await RunProcessAsync(
                settings.PythonPath,
                $"\"{clientScriptPath}\" \"{settings.RemoteExecutionPath}\" \"{targetProjectRoot}\" \"{ueProjectPath}\" \"{commandScriptPath}\"",
                log,
                cancellationToken,
                Path.GetDirectoryName(ueProjectPath));

            var payload = ExtractMarkedJson(output);
            if (payload.TryGetProperty("error", out var errorElement))
            {
                throw new InvalidOperationException(payload.GetProperty("traceback").GetString() ?? errorElement.GetString());
            }

            if (payload.TryGetProperty("noMatchingNode", out var noMatchingNodeElement) && noMatchingNodeElement.ValueKind == JsonValueKind.True)
            {
                throw new InvalidOperationException($"No running Unreal Editor instance was found for project: {ueProjectPath}");
            }

            if (payload.TryGetProperty("success", out var successElement) && successElement.ValueKind == JsonValueKind.False)
            {
                var resultText = payload.TryGetProperty("result", out var resultElement)
                    ? resultElement.GetString()
                    : null;
                var outputText = payload.TryGetProperty("outputText", out var failedOutputElement)
                    ? failedOutputElement.GetString()
                    : null;
                throw new InvalidOperationException(string.Join(
                    Environment.NewLine,
                    new[] { resultText, outputText }.Where(static value => !string.IsNullOrWhiteSpace(value))));
            }

            var flattenedOutput = payload.TryGetProperty("outputText", out var outputElement)
                ? outputElement.GetString() ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(flattenedOutput)
                && payload.TryGetProperty("result", out var fallbackResultElement)
                && fallbackResultElement.ValueKind == JsonValueKind.String)
            {
                flattenedOutput = fallbackResultElement.GetString() ?? string.Empty;
            }

            if (payload.TryGetProperty("reused", out var reusedElement) && reusedElement.ValueKind == JsonValueKind.True)
            {
                log?.Invoke($"Reusing running Unreal Editor for project: {ueProjectPath}");
            }

            return flattenedOutput;
        }
        finally
        {
            TryDeleteDirectory(tempRoot.FullName);
        }
    }

    private static async Task<string> RunProcessAsync(
        string fileName,
        string arguments,
        Action<string>? log,
        CancellationToken cancellationToken,
        string? workingDirectory = null)
    {
        var output = new StringBuilder();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = workingDirectory ?? string.Empty,
            },
            EnableRaisingEvents = true,
        };

        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is null)
            {
                return;
            }

            output.AppendLine(eventArgs.Data);
            log?.Invoke(eventArgs.Data);
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is null)
            {
                return;
            }

            output.AppendLine(eventArgs.Data);
            log?.Invoke(eventArgs.Data);
        };

        if (!process.Start())
        {
            throw new InvalidOperationException($"无法启动进程：{fileName}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"命令执行失败（{process.ExitCode}）：{fileName} {arguments}{Environment.NewLine}{output}");
        }

        return output.ToString();
    }

    private static JsonElement ExtractMarkedJson(string output)
    {
        var matches = Regex.Matches(output, $"{Regex.Escape(JsonBeginMarker)}\\s*(.*?)\\s*{Regex.Escape(JsonEndMarker)}", RegexOptions.Singleline);
        if (matches.Count == 0)
        {
            throw new InvalidOperationException("子进程输出里没有结构化 JSON。");
        }

        Exception? lastException = null;
        string? lastCandidate = null;
        for (var index = matches.Count - 1; index >= 0; index--)
        {
            var candidate = matches[index].Groups[1].Value.Trim();
            var jsonStart = candidate.IndexOf('{');
            var jsonEnd = candidate.LastIndexOf('}');
            if (jsonStart >= 0 && jsonEnd > jsonStart)
            {
                candidate = candidate.Substring(jsonStart, jsonEnd - jsonStart + 1);
            }
            try
            {
                using var document = JsonDocument.Parse(candidate);
                return document.RootElement.Clone();
            }
            catch (Exception exception)
            {
                lastException = exception;
                lastCandidate = candidate;
            }
        }

        var preview = lastCandidate is null
            ? string.Empty
            : $"{Environment.NewLine}候选片段：{lastCandidate[..Math.Min(lastCandidate.Length, 600)]}";
        throw new InvalidOperationException($"子进程输出包含 marker，但没有可解析的 JSON。{preview}", lastException);
    }

    private static void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, true);
            }
        }
        catch
        {
        }
    }

    private static string BuildBlenderWorkerScript() =>
        """
        import bpy
        import contextlib
        import io
        import json
        import socket
        import struct
        import sys
        import traceback

        def read_message(connection):
            header = connection.recv(4)
            if len(header) < 4:
                return None
            length = struct.unpack("<I", header)[0]
            buffer = bytearray()
            while len(buffer) < length:
                chunk = connection.recv(length - len(buffer))
                if not chunk:
                    raise RuntimeError("Client disconnected while sending job payload")
                buffer.extend(chunk)
            return json.loads(buffer.decode("utf-8"))

        def write_message(connection, payload):
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            connection.sendall(struct.pack("<I", len(data)))
            connection.sendall(data)

        def main():
            port = int(sys.argv[sys.argv.index("--") + 1])
            server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            server.bind(("127.0.0.1", port))
            server.listen(5)

            while True:
                connection, _ = server.accept()
                with connection:
                    payload = read_message(connection)
                    if payload is None:
                        continue

                    output = io.StringIO()
                    log_lines = []
                    old_argv = list(sys.argv)
                    try:
                        bpy.ops.wm.read_factory_settings(use_empty=True)
                        sys.argv = ["blender", "--", *payload.get("args", [])]
                        job_globals = {"__name__": "__main__"}
                        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(output):
                            exec(compile(payload["script"], "<glb_worker_job>", "exec"), job_globals, job_globals)
                        write_message(connection, {"success": True, "output": output.getvalue(), "log": log_lines})
                    except Exception:
                        output.write(traceback.format_exc())
                        write_message(connection, {"success": False, "output": output.getvalue(), "log": log_lines})
                    finally:
                        sys.argv = old_argv
                        try:
                            bpy.ops.wm.read_factory_settings(use_empty=True)
                        except Exception:
                            pass

        if __name__ == "__main__":
            main()
        """;

    private static string BuildUeRemoteClientScript() =>
        $$"""
        import importlib.util
        import json
        import os
        import sys
        import time
        import traceback

        LOG_BEGIN = "{{JsonBeginMarker}}"
        LOG_END = "{{JsonEndMarker}}"

        def load_remote_execution(module_path):
            spec = importlib.util.spec_from_file_location("ue_remote_execution", module_path)
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            return module

        def normalize_path(value):
            return os.path.normcase(os.path.abspath(value))

        def flatten_output(entries):
            lines = []
            for entry in entries or []:
                text = entry.get("output")
                if text:
                    lines.append(text)
            return "\n".join(lines)

        def main():
            remote_execution_path, target_project_root, project_path, command_path = sys.argv[1:5]
            target_project_root = normalize_path(target_project_root)
            remote_execution = load_remote_execution(remote_execution_path)
            session = remote_execution.RemoteExecution()
            session.start()
            try:
                deadline = time.time() + 8
                matched_node = None
                while time.time() < deadline:
                    for node in session.remote_nodes:
                        project_root = node.get("project_root")
                        if project_root and normalize_path(project_root) == target_project_root:
                            matched_node = node
                            break
                    if matched_node is not None:
                        break

                    time.sleep(2.0)

                if matched_node is None:
                    payload = {
                        "noMatchingNode": True,
                        "projectRoot": target_project_root,
                    }
                    print(LOG_BEGIN)
                    print(json.dumps(payload, ensure_ascii=False))
                    print(LOG_END)
                    return

                session.open_command_connection(matched_node["node_id"])
                with open(command_path, "r", encoding="utf-8") as handle:
                    command = handle.read()
                command_result = session.run_command(
                    command,
                    unattended=True,
                    exec_mode=remote_execution.MODE_EXEC_FILE,
                    raise_on_failure=False,
                )
                payload = {
                    "reused": True,
                    "nodeId": matched_node.get("node_id"),
                    "projectRoot": matched_node.get("project_root"),
                    "projectName": matched_node.get("project_name"),
                    "success": command_result.get("success"),
                    "result": command_result.get("result"),
                    "outputText": flatten_output(command_result.get("output")),
                }
            except Exception as exception:
                payload = {
                    "error": str(exception),
                    "traceback": traceback.format_exc(),
                }
            finally:
                try:
                    session.stop()
                except Exception:
                    pass

            print(LOG_BEGIN)
            print(json.dumps(payload, ensure_ascii=False))
            print(LOG_END)

        if __name__ == "__main__":
            main()
        """;

    private static string BuildMaterialSlotScript() =>
        $$"""
        import bpy
        import json
        import sys
        import traceback

        LOG_BEGIN = "{{JsonBeginMarker}}"
        LOG_END = "{{JsonEndMarker}}"

        {{BuildBlenderGlbCompatScript()}}

        def main():
            glb_path = sys.argv[sys.argv.index("--") + 1]
            bpy.ops.wm.read_factory_settings(use_empty=True)
            import_glb_compat(glb_path)
            materials = {}
            meshes = []
            for obj in bpy.data.objects:
                if obj.type != "MESH":
                    continue
                names = []
                for slot in obj.material_slots:
                    if slot.material:
                        names.append(slot.material.name)
                        materials.setdefault(slot.material.name, []).append(obj.name)
                meshes.append({"object": obj.name, "materials": names})
            payload = {
                "glbPath": glb_path,
                "meshCount": len(meshes),
                "materials": [{"name": name, "objects": sorted(set(objects))} for name, objects in sorted(materials.items())],
                "meshes": meshes,
            }
            print(LOG_BEGIN)
            print(json.dumps(payload, ensure_ascii=False))
            print(LOG_END)

        try:
            main()
        except Exception as exc:
            print(LOG_BEGIN)
            print(json.dumps({"error": str(exc), "traceback": traceback.format_exc()}, ensure_ascii=False))
            print(LOG_END)
            raise
        """;

    private static string BuildBlenderMaterialScript()
    {
        var textureArray = JsonSerializer.Serialize(TextureExtensions);
        return $$"""
        import bpy
        import json
        import os
        import sys
        import traceback

        LOG_BEGIN = "{{JsonBeginMarker}}"
        LOG_END = "{{JsonEndMarker}}"
        EXTENSIONS = {{textureArray}}

        {{BuildBlenderGlbCompatScript()}}

        def load_args():
            args_path = sys.argv[sys.argv.index("--") + 1]
            with open(args_path, "r", encoding="utf-8") as handle:
                return json.load(handle)

        def resolve_reference(workspace_root, json_path, ref):
            if not ref or not isinstance(ref, str):
                return None
            if ref.startswith("/Game/"):
                relative = ref.split(".", 1)[0][len("/Game/"):]
                base = os.path.join(workspace_root, "Content", *relative.split("/"))
                for ext in EXTENSIONS:
                    candidate = base + ext
                    if os.path.exists(candidate):
                        return candidate
                return None
            if os.path.isabs(ref) and os.path.exists(ref):
                return ref
            candidate = os.path.join(os.path.dirname(json_path), ref)
            return candidate if os.path.exists(candidate) else None

        def choose_texture(textures, *keys):
            for key in keys:
                value = textures.get(key)
                if value:
                    return value
            return None

        def ensure_image(nodes, path, label, location, non_color=False):
            image = bpy.data.images.load(path, check_existing=True)
            node = nodes.new("ShaderNodeTexImage")
            node.name = label
            node.label = label
            node.location = location
            node.image = image
            if non_color:
                node.image.colorspace_settings.name = "Non-Color"
            return node

        def classify_material(material_name, params, props):
            blend_value = None
            if isinstance(props, dict):
                overrides = props.get("BasePropertyOverrides")
                if isinstance(overrides, dict):
                    blend_value = overrides.get("BlendMode")
            if blend_value is None:
                blend_value = params.get("BlendMode")
            blend_text = str(blend_value).lower()
            name_text = material_name.lower()
            if "translucent" in blend_text or "touming" in name_text or "bantou" in name_text:
                return "BLEND"
            if "masked" in blend_text or "mask" in name_text or "lash" in name_text:
                return "CLIP"
            return "OPAQUE"

        def style_settings(material_name):
            name = material_name.lower()
            if "hair" in name:
                return {"saturation": 1.34, "value": 1.12, "emission": 0.10}
            if "eyes" in name or "eye_" in name:
                return {"saturation": 1.22, "value": 1.12, "emission": 0.18}
            if "face" in name or "mask" in name or "lash" in name:
                return {"saturation": 1.08, "value": 1.08, "emission": 0.12}
            if "fashion3_2" in name:
                return {"saturation": 1.18, "value": 1.08, "emission": 0.10}
            return {"saturation": 1.06, "value": 1.05, "emission": 0.08}

        def configure_blend_mode(material, material_name, params, props):
            material.use_backface_culling = False
            if hasattr(material, "show_transparent_back"):
                material.show_transparent_back = True
            blend_mode = classify_material(material_name, params, props)
            if blend_mode == "BLEND":
                material.blend_method = "BLEND"
                if hasattr(material, "shadow_method"):
                    material.shadow_method = "HASHED"
            elif blend_mode == "CLIP":
                material.blend_method = "CLIP"
                material.alpha_threshold = 0.3333
                if hasattr(material, "shadow_method"):
                    material.shadow_method = "CLIP"
            else:
                material.blend_method = "OPAQUE"
                if hasattr(material, "shadow_method"):
                    material.shadow_method = "OPAQUE"
            return blend_mode

        def apply_material(material_name, json_path, workspace_root):
            material = bpy.data.materials.get(material_name)
            if material is None:
                return {"material": material_name, "status": "missing-material-slot", "jsonPath": json_path, "resolvedTextures": {}, "blendMethod": ""}

            with open(json_path, "r", encoding="utf-8") as handle:
                cfg = json.load(handle)
            textures = cfg.get("Textures", {})
            params = cfg.get("Parameters", {})
            props = params.get("Properties", {})

            refs = {
                "baseColor": choose_texture(textures, "BaseColor", "PM_Diffuse"),
                "roughness": choose_texture(textures, "LightMap", "FaceLightMask"),
                "normal": choose_texture(textures, "NomralMap", "NormalMap", "PM_SpecularMasks"),
                "emissive": choose_texture(textures, "EmissiveTex", "PM_Emissive"),
            }
            resolved = {key: resolve_reference(workspace_root, json_path, value) for key, value in refs.items()}

            material.use_nodes = True
            nodes = material.node_tree.nodes
            links = material.node_tree.links
            nodes.clear()

            output_node = nodes.new("ShaderNodeOutputMaterial")
            output_node.location = (500, 0)
            bsdf = nodes.new("ShaderNodeBsdfPrincipled")
            bsdf.location = (120, 0)
            bsdf.inputs["Metallic"].default_value = 0.0
            bsdf.inputs["Roughness"].default_value = 0.85
            links.new(bsdf.outputs["BSDF"], output_node.inputs["Surface"])

            style = style_settings(material_name)
            base_node = None
            color_output = None
            if resolved["baseColor"]:
                base_node = ensure_image(nodes, resolved["baseColor"], "BaseColor", (-700, 220), non_color=False)
                hue = nodes.new("ShaderNodeHueSaturation")
                hue.name = "ToonColorBoost"
                hue.label = "Toon Color Boost"
                hue.location = (-320, 220)
                hue.inputs["Saturation"].default_value = style["saturation"]
                hue.inputs["Value"].default_value = style["value"]
                links.new(base_node.outputs["Color"], hue.inputs["Color"])
                color_output = hue.outputs["Color"]
                links.new(color_output, bsdf.inputs["Base Color"])
                if not resolved["emissive"] and "Emission Color" in bsdf.inputs:
                    links.new(color_output, bsdf.inputs["Emission Color"])
                if not resolved["emissive"] and "Emission Strength" in bsdf.inputs:
                    bsdf.inputs["Emission Strength"].default_value = style["emission"]

            if resolved["roughness"]:
                roughness_node = ensure_image(nodes, resolved["roughness"], "RoughnessMask", (-700, -40), non_color=True)
                links.new(roughness_node.outputs["Color"], bsdf.inputs["Roughness"])

            if resolved["normal"]:
                normal_texture = ensure_image(nodes, resolved["normal"], "NormalMap", (-700, -320), non_color=True)
                normal_map = nodes.new("ShaderNodeNormalMap")
                normal_map.location = (-280, -320)
                normal_map.inputs["Strength"].default_value = 0.65
                links.new(normal_texture.outputs["Color"], normal_map.inputs["Color"])
                links.new(normal_map.outputs["Normal"], bsdf.inputs["Normal"])

            if resolved["emissive"]:
                emissive_node = ensure_image(nodes, resolved["emissive"], "Emissive", (-700, 470), non_color=False)
                links.new(emissive_node.outputs["Color"], bsdf.inputs["Emission Color"])
                bsdf.inputs["Emission Strength"].default_value = 1.0

            ue_blend_mode = configure_blend_mode(material, material_name, params, props)
            ue_blend_enum = {
                "BLEND": "BLEND_TRANSLUCENT",
                "CLIP": "BLEND_MASKED",
                "OPAQUE": "BLEND_OPAQUE",
            }.get(ue_blend_mode, "BLEND_OPAQUE")
            if base_node and material.blend_method != "OPAQUE":
                links.new(base_node.outputs["Alpha"], bsdf.inputs["Alpha"])

            return {
                "material": material_name,
                "status": "updated",
                "jsonPath": json_path,
                "resolvedTextures": resolved,
                "blendMethod": material.blend_method,
                "ueBlendMode": ue_blend_enum,
                "doubleSided": True,
            }

        def main():
            args = load_args()
            glb_path = args["glbPath"]
            output_blend = args["outputBlend"]
            export_glb = args["exportGlb"]
            report_path = args["reportPath"]
            workspace_root = args["workspaceRoot"]
            material_json_map = args["materialJsonMap"]

            bpy.ops.wm.read_factory_settings(use_empty=True)
            existing_objects = {obj.name for obj in bpy.data.objects}
            import_glb_compat(glb_path)
            imported_objects = [obj for obj in bpy.data.objects if obj.name not in existing_objects]

            report = []
            for material_name, json_path in material_json_map.items():
                report.append(apply_material(material_name, json_path, workspace_root))

            bpy.context.preferences.filepaths.save_version = 0
            bpy.ops.wm.save_as_mainfile(filepath=output_blend)
            bpy.ops.object.select_all(action="DESELECT")
            for obj in imported_objects:
                obj.select_set(True)
            if imported_objects:
                bpy.context.view_layer.objects.active = imported_objects[0]

            bpy.ops.export_scene.gltf(
                filepath=export_glb,
                export_format="GLB",
                use_selection=True,
                export_animations=False,
                export_apply=False,
                export_lights=False,
                export_cameras=False,
            )

            payload = {
                "outputBlend": output_blend,
                "exportGlb": export_glb,
                "materials": report,
                "exportSizeMb": round(os.path.getsize(export_glb) / 1024 / 1024, 2),
                "outputDirectory": os.path.dirname(export_glb),
            }
            with open(report_path, "w", encoding="utf-8") as handle:
                json.dump(payload, handle, ensure_ascii=False, indent=2)
            print(LOG_BEGIN)
            print(json.dumps(payload, ensure_ascii=False))
            print(LOG_END)

        try:
            main()
        except Exception as exc:
            print(LOG_BEGIN)
            print(json.dumps({"error": str(exc), "traceback": traceback.format_exc()}, ensure_ascii=False))
            print(LOG_END)
            raise
        """;
    }

    private static string BuildBlenderGlbCompatScript() =>
        """
        def read_glb_document(source_path):
            import json
            import struct

            with open(source_path, "rb") as handle:
                data = handle.read()

            if len(data) < 20 or data[:4] != b"glTF":
                return None, None, None

            version, total_length = struct.unpack_from("<II", data, 4)
            if version != 2 or total_length > len(data):
                return None, None, None

            offset = 12
            chunks = []
            document = None
            while offset + 8 <= total_length:
                chunk_length, chunk_type = struct.unpack_from("<II", data, offset)
                offset += 8
                chunk_data = data[offset:offset + chunk_length]
                offset += chunk_length
                if chunk_type == 0x4E4F534A:
                    document = json.loads(chunk_data.rstrip(b" \t\r\n\x00").decode("utf-8"))
                    chunks.append((chunk_type, None))
                else:
                    chunks.append((chunk_type, chunk_data))

            if document is None:
                return None, None, None

            return data, chunks, document

        def has_blender_unsafe_morph_targets(document):
            for mesh in document.get("meshes", []):
                if not isinstance(mesh, dict):
                    continue
                max_targets = 0
                primitive_targets = []
                for primitive in mesh.get("primitives", []):
                    targets = primitive.get("targets") if isinstance(primitive, dict) else None
                    targets = targets if isinstance(targets, list) else []
                    primitive_targets.append(targets)
                    max_targets = max(max_targets, len(targets))

                weights = mesh.get("weights")
                expected_targets = max(max_targets, len(weights) if isinstance(weights, list) else 0)
                if expected_targets == 0:
                    continue

                for targets in primitive_targets:
                    if targets and len(targets) < expected_targets:
                        return True

            return False

        def make_morphless_glb(source_path, force=False):
            import json
            import os
            import struct
            import tempfile

            data, chunks, document = read_glb_document(source_path)
            if document is None:
                return None

            if not force and not has_blender_unsafe_morph_targets(document):
                return None

            changed = False
            for mesh in document.get("meshes", []):
                if isinstance(mesh, dict) and "weights" in mesh:
                    mesh.pop("weights", None)
                    changed = True
                for primitive in mesh.get("primitives", []) if isinstance(mesh, dict) else []:
                    if isinstance(primitive, dict) and "targets" in primitive:
                        primitive.pop("targets", None)
                        changed = True

            for node in document.get("nodes", []):
                if isinstance(node, dict) and "weights" in node:
                    node.pop("weights", None)
                    changed = True

            for animation in document.get("animations", []):
                if not isinstance(animation, dict):
                    continue
                channels = animation.get("channels")
                if not isinstance(channels, list):
                    continue
                kept = []
                for channel in channels:
                    target = channel.get("target") if isinstance(channel, dict) else None
                    if isinstance(target, dict) and target.get("path") == "weights":
                        changed = True
                        continue
                    kept.append(channel)
                animation["channels"] = kept

            if isinstance(document.get("animations"), list):
                original_count = len(document["animations"])
                document["animations"] = [
                    animation for animation in document["animations"]
                    if not isinstance(animation, dict) or animation.get("channels")
                ]
                changed = changed or len(document["animations"]) != original_count

            if not changed:
                return None

            json_bytes = json.dumps(document, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
            json_bytes += b" " * ((4 - len(json_bytes) % 4) % 4)

            rebuilt_chunks = []
            for chunk_type, chunk_data in chunks:
                if chunk_type == 0x4E4F534A:
                    chunk_data = json_bytes
                rebuilt_chunks.append((chunk_type, chunk_data))

            new_length = 12 + sum(8 + len(chunk_data) for _, chunk_data in rebuilt_chunks)
            output = bytearray()
            output += struct.pack("<4sII", b"glTF", 2, new_length)
            for chunk_type, chunk_data in rebuilt_chunks:
                output += struct.pack("<II", len(chunk_data), chunk_type)
                output += chunk_data

            stem = os.path.splitext(os.path.basename(source_path))[0]
            handle = tempfile.NamedTemporaryFile(prefix=f"{stem}_morphless_", suffix=".glb", delete=False)
            handle.write(output)
            handle.close()
            return handle.name

        def import_glb_compat(glb_path):
            fallback_path = make_morphless_glb(glb_path, force=False)
            if fallback_path:
                bpy.ops.import_scene.gltf(filepath=fallback_path)
                return fallback_path

            try:
                bpy.ops.import_scene.gltf(filepath=glb_path)
                return glb_path
            except Exception as first_error:
                fallback_path = make_morphless_glb(glb_path, force=True)
                if not fallback_path:
                    raise
                bpy.ops.wm.read_factory_settings(use_empty=True)
                try:
                    bpy.ops.import_scene.gltf(filepath=fallback_path)
                    return fallback_path
                except Exception:
                    raise first_error
        """;

    private static string BuildUeImportScript(
        string sourceGlb,
        string contentPath,
        string materializedRootName,
        string originalRootName,
        IReadOnlyList<MaterializeMaterialItem> materials)
    {
        var materialManifest = JsonSerializer.Serialize(materials, JsonOptions);
        return $$"""
        import json
        import os
        import re
        import traceback
        import unreal

        LOG_BEGIN = "{{JsonBeginMarker}}"
        LOG_END = "{{JsonEndMarker}}"
        SOURCE_GLB = r"{{sourceGlb}}"
        CONTENT_PATH = r"{{contentPath}}"
        MATERIALIZED_ROOT = r"{{materializedRootName}}"
        ORIGINAL_ROOT = r"{{originalRootName}}"
        MATERIALS = json.loads(r'''{{materialManifest}}''')

        def package_path(asset_data):
            package_name = getattr(asset_data, "package_name", None)
            return str(package_name) if package_name is not None else ""

        def collect_subdirs(asset_data_list):
            subdirs = set()
            for asset in asset_data_list:
                package = package_path(asset)
                if not package:
                    continue
                parent = package.rsplit("/", 1)[0]
                while parent and parent != CONTENT_PATH and parent.startswith(CONTENT_PATH + "/"):
                    subdirs.add(parent)
                    parent = parent.rsplit("/", 1)[0]
            return sorted(subdirs, key=lambda item: item.count("/"), reverse=True)

        def flatten_assets(asset_data_list):
            for asset in asset_data_list:
                package = package_path(asset)
                if not package:
                    continue
                asset_name = str(getattr(asset, "asset_name", ""))
                target_name = asset_name.replace(MATERIALIZED_ROOT, ORIGINAL_ROOT, 1)
                parent = package.rsplit("/", 1)[0]
                if parent == CONTENT_PATH:
                    target = f"{CONTENT_PATH}/{target_name}"
                    if target == package:
                        continue
                else:
                    target = f"{CONTENT_PATH}/{target_name}"
                if target == package:
                    continue
                if unreal.EditorAssetLibrary.does_asset_exist(target):
                    unreal.EditorAssetLibrary.delete_asset(target)
                ok = unreal.EditorAssetLibrary.rename_asset(package, target)
                if not ok:
                    raise RuntimeError(f"rename_asset failed: {package} -> {target}")

        def list_assets():
            registry = unreal.AssetRegistryHelpers.get_asset_registry()
            return registry.get_assets_by_path(CONTENT_PATH, recursive=True)

        def object_path_strings(asset_data_list):
            result = []
            for asset in asset_data_list:
                object_path = getattr(asset, "object_path", None)
                if object_path is not None and hasattr(object_path, "string"):
                    result.append(object_path.string)
                    continue
                package = package_path(asset)
                if package:
                    asset_name = str(getattr(asset, "asset_name", ""))
                    result.append(f"{package}.{asset_name}")
            return sorted(result)

        def asset_class_name(asset_data):
            class_path = getattr(asset_data, "asset_class_path", None)
            if class_path is not None:
                asset_name = getattr(class_path, "asset_name", None)
                if asset_name is not None:
                    return str(asset_name)
            asset_class = getattr(asset_data, "asset_class", None)
            return str(asset_class) if asset_class is not None else ""

        def safe_asset_name(name):
            safe = re.sub(r"[^A-Za-z0-9_]+", "_", name)
            safe = re.sub(r"_+", "_", safe).strip("_")
            return safe or "Material"

        def enum_value(enum_type, name):
            return getattr(enum_type, name)

        def set_editor_property_any(obj, names, value):
            for name in names:
                try:
                    obj.set_editor_property(name, value)
                    return True
                except Exception:
                    pass
            return False

        def safe_post_edit_change(obj):
            try:
                if hasattr(obj, "post_edit_change"):
                    obj.post_edit_change()
            except Exception:
                pass

        def classify_material(name, blend_method):
            text = f"{name} {blend_method}".lower()
            if "mask" in text or "lash" in text or "clip" in text or "masked" in text:
                return "BLEND_MASKED"
            if "touming" in text or "bantou" in text or "translucent" in text or text.endswith(" blend"):
                return "BLEND_TRANSLUCENT"
            return "BLEND_OPAQUE"

        def style_values(name):
            text = name.lower()
            if "hair" in text:
                return {"tint": (1.45, 0.72, 0.88), "emissive": 0.18, "roughness": 0.78, "specular": 0.12}
            if "eyes" in text or "eye_" in text:
                return {"tint": (1.22, 1.05, 1.10), "emissive": 0.26, "roughness": 0.55, "specular": 0.22}
            if "face" in text or "skin" in text:
                return {"tint": (1.12, 1.04, 1.03), "emissive": 0.20, "roughness": 0.82, "specular": 0.10}
            if "fashion3_2" in text:
                return {"tint": (1.24, 0.90, 1.00), "emissive": 0.16, "roughness": 0.80, "specular": 0.12}
            return {"tint": (1.10, 1.05, 1.00), "emissive": 0.14, "roughness": 0.84, "specular": 0.10}

        def texture_path_for_source(source_path, assets):
            if not source_path:
                return None
            stem = os.path.splitext(os.path.basename(source_path))[0]
            exact = f"{CONTENT_PATH}/{stem}.{stem}"
            if unreal.EditorAssetLibrary.does_asset_exist(exact):
                return exact
            stem_lower = stem.lower()
            for asset in assets:
                if asset_class_name(asset) != "Texture2D":
                    continue
                name = str(getattr(asset, "asset_name", ""))
                if name.lower() == stem_lower or name.lower().startswith(stem_lower):
                    package = package_path(asset)
                    return f"{package}.{name}"
            return None

        def patch_texture_settings(materials, assets):
            patched = []
            for entry in materials:
                textures = entry.get("ResolvedTextures") or entry.get("resolvedTextures") or {}
                for key, source in textures.items():
                    texture_path = texture_path_for_source(source, assets)
                    if not texture_path:
                        continue
                    texture = unreal.EditorAssetLibrary.load_asset(texture_path)
                    if not texture:
                        continue
                    key_text = key.lower()
                    name_text = os.path.splitext(os.path.basename(source or ""))[0].lower()
                    is_normal = key_text == "normal" or "_n_" in name_text or name_text.endswith("_n") or "normal" in name_text
                    is_linear = key_text in ("roughness", "metallic", "mask") or "_m_" in name_text or name_text.endswith("_m") or "linear" in name_text
                    if is_normal:
                        set_editor_property_any(texture, ["compression_settings"], enum_value(unreal.TextureCompressionSettings, "TC_NORMALMAP"))
                        set_editor_property_any(texture, ["srgb", "sRGB"], False)
                    elif is_linear:
                        set_editor_property_any(texture, ["compression_settings"], enum_value(unreal.TextureCompressionSettings, "TC_DEFAULT"))
                        set_editor_property_any(texture, ["srgb", "sRGB"], False)
                    else:
                        set_editor_property_any(texture, ["srgb", "sRGB"], True)
                    unreal.EditorAssetLibrary.save_loaded_asset(texture)
                    patched.append(texture_path)
            return sorted(set(patched))

        def patch_material_instance_overrides(material_path, blend_mode):
            material = unreal.EditorAssetLibrary.load_asset(material_path)
            if not material:
                return False
            try:
                if material.get_class().get_name() == "MaterialInstanceConstant":
                    set_editor_property_any(material, ["override_base_properties", "b_override_base_properties"], True)
                    overrides = material.get_editor_property("base_property_overrides")
                    set_editor_property_any(overrides, ["override_blend_mode", "b_override_blend_mode", "bOverride_BlendMode"], True)
                    set_editor_property_any(overrides, ["override_two_sided", "b_override_two_sided", "bOverride_TwoSided"], True)
                    set_editor_property_any(overrides, ["override_shading_model", "b_override_shading_model", "bOverride_ShadingModel"], True)
                    set_editor_property_any(overrides, ["blend_mode", "BlendMode"], enum_value(unreal.BlendMode, blend_mode))
                    set_editor_property_any(overrides, ["two_sided", "TwoSided"], True)
                    set_editor_property_any(overrides, ["shading_model", "ShadingModel"], enum_value(unreal.MaterialShadingModel, "MSM_DEFAULT_LIT"))
                    if blend_mode == "BLEND_MASKED":
                        set_editor_property_any(overrides, ["override_opacity_mask_clip_value", "b_override_opacity_mask_clip_value", "bOverride_OpacityMaskClipValue"], True)
                        set_editor_property_any(overrides, ["opacity_mask_clip_value", "OpacityMaskClipValue"], 0.35)
                    material.set_editor_property("base_property_overrides", overrides)
                    safe_post_edit_change(material)
                    unreal.EditorAssetLibrary.save_loaded_asset(material)
                    return True
            except Exception:
                pass
            return False

        def clear_material_graph(material):
            editing = unreal.MaterialEditingLibrary
            try:
                editing.delete_all_material_expressions(material)
            except Exception:
                pass
            expressions = []
            try:
                expressions.extend(list(editing.get_material_expressions(material)))
            except Exception:
                pass
            try:
                expressions.extend(list(material.get_editor_property("expressions")))
            except Exception:
                pass
            seen = set()
            for expression in expressions:
                key = str(expression.get_path_name()) if hasattr(expression, "get_path_name") else str(id(expression))
                if key in seen:
                    continue
                seen.add(key)
                try:
                    editing.delete_material_expression(material, expression)
                except Exception:
                    pass

        def create_texture_sample(material, texture, x, y, sampler_type=None):
            editing = unreal.MaterialEditingLibrary
            expression = editing.create_material_expression(material, unreal.MaterialExpressionTextureSample, x, y)
            expression.set_editor_property("texture", texture)
            if sampler_type:
                set_editor_property_any(expression, ["sampler_type", "SamplerType"], sampler_type)
            return expression

        def create_constant(material, value, x, y):
            editing = unreal.MaterialEditingLibrary
            expression = editing.create_material_expression(material, unreal.MaterialExpressionConstant, x, y)
            set_editor_property_any(expression, ["r", "R"], float(value))
            return expression

        def create_tint(material, values, x, y):
            editing = unreal.MaterialEditingLibrary
            expression = editing.create_material_expression(material, unreal.MaterialExpressionConstant3Vector, x, y)
            color = unreal.LinearColor(float(values[0]), float(values[1]), float(values[2]), 1.0)
            set_editor_property_any(expression, ["constant", "Constant"], color)
            return expression

        def connect_expression(source, source_output, target, target_input):
            unreal.MaterialEditingLibrary.connect_material_expressions(source, source_output, target, target_input)

        def connect_property(source, source_output, property_name):
            prop = enum_value(unreal.MaterialProperty, property_name)
            unreal.MaterialEditingLibrary.connect_material_property(source, source_output, prop)

        def make_toon_material(entry, assets):
            source_name = entry.get("Material") or entry.get("material")
            if not source_name:
                return None
            blend_method = entry.get("UeBlendMode") or entry.get("ueBlendMode") or entry.get("BlendMethod") or entry.get("blendMethod") or ""
            blend_mode = classify_material(source_name, blend_method)
            style = style_values(source_name)
            toon_name = safe_asset_name(f"M_Toon_{source_name}")
            toon_path = f"{CONTENT_PATH}/{toon_name}.{toon_name}"
            material = None
            if unreal.EditorAssetLibrary.does_asset_exist(toon_path):
                try:
                    unreal.EditorAssetLibrary.delete_asset(toon_path)
                except Exception:
                    pass
            if not unreal.EditorAssetLibrary.does_asset_exist(toon_path):
                material = unreal.AssetToolsHelpers.get_asset_tools().create_asset(
                    toon_name,
                    CONTENT_PATH,
                    unreal.Material,
                    unreal.MaterialFactoryNew(),
                )
            if material is None:
                material = unreal.EditorAssetLibrary.load_asset(toon_path)
            if material is None:
                return None

            clear_material_graph(material)
            set_editor_property_any(material, ["blend_mode", "BlendMode"], enum_value(unreal.BlendMode, blend_mode))
            set_editor_property_any(material, ["two_sided", "TwoSided"], True)
            set_editor_property_any(material, ["shading_model", "ShadingModel"], enum_value(unreal.MaterialShadingModel, "MSM_DEFAULT_LIT"))
            if blend_mode == "BLEND_MASKED":
                set_editor_property_any(material, ["opacity_mask_clip_value", "OpacityMaskClipValue"], 0.35)

            textures = entry.get("ResolvedTextures") or entry.get("resolvedTextures") or {}
            base_texture_path = texture_path_for_source(textures.get("baseColor"), assets)
            normal_texture_path = texture_path_for_source(textures.get("normal"), assets)
            base_texture = unreal.EditorAssetLibrary.load_asset(base_texture_path) if base_texture_path else None
            normal_texture = unreal.EditorAssetLibrary.load_asset(normal_texture_path) if normal_texture_path else None

            editing = unreal.MaterialEditingLibrary
            base_output = None
            alpha_source = None
            if base_texture:
                base = create_texture_sample(material, base_texture, -780, -120)
                tint = create_tint(material, style["tint"], -780, 120)
                multiply = editing.create_material_expression(material, unreal.MaterialExpressionMultiply, -480, -70)
                connect_expression(base, "RGB", multiply, "A")
                connect_expression(tint, "", multiply, "B")
                base_output = multiply
                alpha_source = base
                connect_property(multiply, "", "MP_BASE_COLOR")

                emissive_strength = create_constant(material, style["emissive"], -260, 160)
                emissive = editing.create_material_expression(material, unreal.MaterialExpressionMultiply, -40, 80)
                connect_expression(multiply, "", emissive, "A")
                connect_expression(emissive_strength, "", emissive, "B")
                connect_property(emissive, "", "MP_EMISSIVE_COLOR")

            if normal_texture:
                normal_sample = create_texture_sample(
                    material,
                    normal_texture,
                    -760,
                    -420,
                    enum_value(unreal.MaterialSamplerType, "SAMPLERTYPE_NORMAL"),
                )
                connect_property(normal_sample, "RGB", "MP_NORMAL")

            roughness = create_constant(material, style["roughness"], -360, -330)
            specular = create_constant(material, style["specular"], -360, -240)
            metallic = create_constant(material, 0.0, -360, -150)
            connect_property(roughness, "", "MP_ROUGHNESS")
            connect_property(specular, "", "MP_SPECULAR")
            connect_property(metallic, "", "MP_METALLIC")

            if alpha_source and blend_mode == "BLEND_MASKED":
                connect_property(alpha_source, "A", "MP_OPACITY_MASK")
            elif alpha_source and blend_mode == "BLEND_TRANSLUCENT":
                connect_property(alpha_source, "A", "MP_OPACITY")

            try:
                editing.layout_material_expressions(material)
            except Exception:
                pass
            try:
                editing.recompile_material(material)
            except Exception:
                pass
            safe_post_edit_change(material)
            unreal.EditorAssetLibrary.save_loaded_asset(material)

            imported_path = f"{CONTENT_PATH}/{source_name}.{source_name}"
            patch_material_instance_overrides(imported_path, blend_mode)
            return {"source": source_name, "materialPath": toon_path, "blendMode": blend_mode}

        def find_primary_mesh_asset(asset_data_list):
            preferred_path = f"{CONTENT_PATH}/{ORIGINAL_ROOT}.{ORIGINAL_ROOT}"
            preferred_mesh = unreal.EditorAssetLibrary.load_asset(preferred_path)
            if preferred_mesh:
                return preferred_mesh
            for asset in asset_data_list:
                if asset_class_name(asset) not in ("SkeletalMesh", "StaticMesh"):
                    continue
                package = package_path(asset)
                asset_name = str(getattr(asset, "asset_name", ""))
                if package == f"{CONTENT_PATH}/{ORIGINAL_ROOT}" or asset_name == ORIGINAL_ROOT:
                    candidate = unreal.EditorAssetLibrary.load_asset(f"{package}.{asset_name}")
                    if candidate:
                        return candidate
            return None

        def read_material_slots(mesh):
            for property_name in ("materials", "static_materials"):
                try:
                    return list(mesh.get_editor_property(property_name)), property_name
                except Exception:
                    pass
            return [], None

        def material_slot_names(slot):
            names = []
            for property_name in ("material_slot_name", "imported_material_slot_name"):
                try:
                    value = slot.get_editor_property(property_name)
                    if value is not None:
                        names.append(str(value))
                except Exception:
                    pass
            return [name for name in names if name]

        def find_slot_index(mesh, slots, source_name):
            if hasattr(mesh, "get_material_index"):
                try:
                    index = int(mesh.get_material_index(source_name))
                    if index >= 0:
                        return index
                except Exception:
                    pass

            source_lower = source_name.lower()
            for index, slot in enumerate(slots):
                for slot_name in material_slot_names(slot):
                    if slot_name.lower() == source_lower:
                        return index
            return -1

        def assign_material_to_slot(mesh, slots, slot_property, slot_index, material):
            try:
                mesh.set_material(slot_index, material)
                return True
            except Exception:
                pass

            if not slot_property or slot_index < 0 or slot_index >= len(slots):
                return False

            try:
                slot = slots[slot_index]
                if not set_editor_property_any(slot, ["material_interface", "material", "MaterialInterface"], material):
                    return False
                slots[slot_index] = slot
                mesh.set_editor_property(slot_property, slots)
                return True
            except Exception:
                return False

        def assign_toon_materials(toon_materials, asset_data_list):
            mesh = find_primary_mesh_asset(asset_data_list)
            warnings = []
            if not mesh:
                warnings.append("未找到可分配材质的 StaticMesh 或 SkeletalMesh，跳过材质槽回写。")
                return [], warnings

            by_source = {item["source"]: item["materialPath"] for item in toon_materials if item}
            assignments = []
            slots, slot_property = read_material_slots(mesh)
            mesh_class = mesh.get_class().get_name() if hasattr(mesh, "get_class") else type(mesh).__name__

            for source_name, material_path in by_source.items():
                material = unreal.EditorAssetLibrary.load_asset(material_path)
                if not material:
                    warnings.append(f"材质槽 {source_name} 对应的 Toon 材质未加载成功：{material_path}")
                    continue

                slot_index = find_slot_index(mesh, slots, source_name)
                if slot_index < 0:
                    warnings.append(f"{mesh_class} 未找到材质槽 {source_name}，跳过回写。")
                    continue

                if not assign_material_to_slot(mesh, slots, slot_property, slot_index, material):
                    warnings.append(f"{mesh_class} 的材质槽 {source_name} 回写失败，跳过该槽位。")
                    continue

                assignments.append({"slotIndex": slot_index, "slotName": source_name, "materialPath": material_path})

            safe_post_edit_change(mesh)
            unreal.EditorAssetLibrary.save_loaded_asset(mesh)
            return assignments, warnings

        def main():
            unreal.EditorAssetLibrary.make_directory(CONTENT_PATH)
            manager = unreal.InterchangeManager.get_interchange_manager_scripted()
            source_data = unreal.InterchangeManager.create_source_data(SOURCE_GLB)
            params = unreal.ImportAssetParameters()
            params.is_automated = True
            params.replace_existing = True
            imported = manager.import_asset(CONTENT_PATH, source_data, params)
            if not imported:
                raise RuntimeError("Interchange import_asset returned no assets")

            assets = list_assets()
            flatten_assets(assets)
            assets = list_assets()
            extra_dirs = collect_subdirs(assets)
            for directory in extra_dirs:
                unreal.EditorAssetLibrary.delete_directory(directory)
            assets = list_assets()
            patched_textures = patch_texture_settings(MATERIALS, assets)
            assets = list_assets()
            toon_materials = []
            for entry in MATERIALS:
                toon_material = make_toon_material(entry, assets)
                if toon_material:
                    toon_materials.append(toon_material)
            assigned_slots, assignment_warnings = assign_toon_materials(toon_materials, assets)
            unreal.EditorLoadingAndSavingUtils.save_dirty_packages(True, True)
            assets = list_assets()
            payload = {
                "success": True,
                "contentPath": CONTENT_PATH,
                "sourceGlb": SOURCE_GLB,
                "importedAssets": object_path_strings(assets),
                "assetCount": len(assets),
                "flattenedDirectories": extra_dirs,
                "patchedTextures": patched_textures,
                "toonMaterials": toon_materials,
                "assignedSlots": assigned_slots,
                "warnings": assignment_warnings,
            }
            print(LOG_BEGIN)
            print(json.dumps(payload, ensure_ascii=False))
            print(LOG_END)

        try:
            main()
        except Exception as exc:
            print(LOG_BEGIN)
            print(json.dumps({"error": str(exc), "traceback": traceback.format_exc()}, ensure_ascii=False))
            print(LOG_END)
            raise
        """;
    }

    private sealed record ProcessInfo(string? FileName, string? MainWindowTitle);
}
