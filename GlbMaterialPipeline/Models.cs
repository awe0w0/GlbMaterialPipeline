using System.Text.Json.Serialization;

namespace GlbMaterialPipeline;

public sealed class AppConfig
{
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string BlenderPath { get; set; } = string.Empty;
    public string UeProjectPath { get; set; } = string.Empty;
    public string UeEditorPath { get; set; } = string.Empty;
    public List<string> SelectedGlbPaths { get; set; } = [];
}

public sealed class GlbListItem
{
    public required string SourcePath { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string UePackagePath { get; init; }
    public required OutputPaths OutputPaths { get; init; }

    [JsonIgnore]
    public string DisplayName => Path.GetFileName(SourcePath);

    public override string ToString() => DisplayName;
}

public sealed class OutputPaths
{
    public required string SourceDirectory { get; init; }
    public required string MaterializedBlendPath { get; init; }
    public required string MaterializedGlbPath { get; init; }
    public required string ReportPath { get; init; }
}

public sealed class EnvironmentInfo
{
    public string? BlenderPath { get; set; }
    public bool BlenderRunning { get; set; }
    public string? BlenderWindow { get; set; }
    public string? BlenderVersion { get; set; }
    public string? UeProjectPath { get; set; }
    public string? UeEditorPath { get; set; }
    public string? UeCmdPath { get; set; }
    public bool UeRunning { get; set; }
    public string? UeWindow { get; set; }
    public string? EngineAssociation { get; set; }
    public bool PythonPluginEnabled { get; set; }
    public List<string> Issues { get; } = [];

    [JsonIgnore]
    public bool Ok => !string.IsNullOrWhiteSpace(BlenderPath)
        && !string.IsNullOrWhiteSpace(UeProjectPath)
        && !string.IsNullOrWhiteSpace(UeEditorPath)
        && !string.IsNullOrWhiteSpace(UeCmdPath);
}

public sealed class MaterialSlotReport
{
    public string GlbPath { get; set; } = string.Empty;
    public int MeshCount { get; set; }
    public List<MaterialSlotItem> Materials { get; set; } = [];
    public List<MeshSlotItem> Meshes { get; set; } = [];
}

public sealed class MaterialSlotItem
{
    public string Name { get; set; } = string.Empty;
    public List<string> Objects { get; set; } = [];
}

public sealed class MeshSlotItem
{
    public string Object { get; set; } = string.Empty;
    public List<string> Materials { get; set; } = [];
}

public sealed class ValidationReport
{
    public string GlbPath { get; set; } = string.Empty;
    public string WorkspaceRoot { get; set; } = string.Empty;
    public int MeshCount { get; set; }
    public List<ValidationMaterialItem> Materials { get; set; } = [];
    public List<string> MissingJson { get; set; } = [];
    public List<MissingTextureItem> MissingTextures { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public bool Complete { get; set; }
}

public sealed class ValidationMaterialItem
{
    public string Name { get; set; } = string.Empty;
    public List<string> Objects { get; set; } = [];
    public string? JsonPath { get; set; }
    public List<TextureReferenceItem> Textures { get; set; } = [];
}

public sealed class TextureReferenceItem
{
    public string Key { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string? ResolvedPath { get; set; }
}

public sealed class MissingTextureItem
{
    public string Material { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

public sealed class MaterializeResult
{
    public string OutputBlend { get; set; } = string.Empty;
    public string ExportGlb { get; set; } = string.Empty;
    public List<MaterializeMaterialItem> Materials { get; set; } = [];
    public decimal ExportSizeMb { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
}

public sealed class MaterializeMaterialItem
{
    public string Material { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public Dictionary<string, string?> ResolvedTextures { get; set; } = [];
    public string BlendMethod { get; set; } = string.Empty;
    public string UeBlendMode { get; set; } = string.Empty;
    public bool DoubleSided { get; set; }
}

public sealed class ImportResult
{
    public bool Success { get; set; }
    public string ContentPath { get; set; } = string.Empty;
    public string SourceGlb { get; set; } = string.Empty;
    public List<string> ImportedAssets { get; set; } = [];
    public int AssetCount { get; set; }
    public List<string> FlattenedDirectories { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}
