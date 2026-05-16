namespace GlbMaterialPipeline.Tests;

public sealed class PipelineServiceTests
{
    private const string SampleGlbEnv = "GLB_PIPELINE_SAMPLE_GLB";
    private const string SampleUeProjectEnv = "GLB_PIPELINE_SAMPLE_UEPROJECT";
    private const string StaticMeshGlbEnv = "GLB_PIPELINE_STATICMESH_GLB";

    [Fact]
    public void FindWorkspaceRoot_Returns_Project_Root()
    {
        var root = PipelineService.FindWorkspaceRoot(@"C:\Demo\Project\Content\Characters\Hero\hero.glb");
        Assert.Equal(@"C:\Demo\Project", root);
    }

    [Fact]
    public void BuildOutputPaths_Uses_Source_Directory_Without_Extra_Folders()
    {
        var output = PipelineService.BuildOutputPaths(@"C:\Demo\Project\Content\Characters\Hero\hero.glb");
        Assert.Equal(@"C:\Demo\Project\Content\Characters\Hero", output.SourceDirectory);
        Assert.Equal(@"C:\Demo\Project\Content\Characters\Hero\hero_materialized.blend", output.MaterializedBlendPath);
        Assert.Equal(@"C:\Demo\Project\Content\Characters\Hero\hero_materialized.glb", output.MaterializedGlbPath);
        Assert.Equal(@"C:\Demo\Project\Content\Characters\Hero\hero_materialize_report.json", output.ReportPath);
    }

    [Fact]
    public void DerivePackagePath_Uses_Original_Content_Directory()
    {
        var packagePath = PipelineService.DerivePackagePath(@"C:\Demo\Project\Content\Characters\Hero\hero.glb", @"C:\Demo\Project");
        Assert.Equal("/Game/Characters/Hero", packagePath);
    }

    [Fact(Timeout = 600000)]
    public async Task Sample_Glb_Can_Be_Validated_Materialized_And_Imported()
    {
        var glbPath = GetOptionalPath(SampleGlbEnv);
        var ueProject = GetOptionalPath(SampleUeProjectEnv);
        if (glbPath is null || ueProject is null)
        {
            return;
        }

        var item = PipelineService.CreateGlbItem(glbPath);
        var environment = PipelineService.CheckEnvironment(glbPath, item.WorkspaceRoot, null, ueProject, null);

        Assert.True(environment.Ok);
        Assert.False(environment.UeRunning);
        Assert.True(environment.PythonPluginEnabled);

        var validation = await PipelineService.ValidateMaterialChainAsync(item, environment.BlenderPath!, _ => { });
        Assert.True(validation.Complete);

        var materialized = await PipelineService.MaterializeAsync(item, environment.BlenderPath!, validation, _ => { });
        Assert.True(File.Exists(materialized.OutputBlend));
        Assert.True(File.Exists(materialized.ExportGlb));
        Assert.Equal(Path.GetDirectoryName(glbPath), materialized.OutputDirectory);

        var import = await PipelineService.ImportToUeAsync(item, materialized, ueProject, environment.UeCmdPath!, _ => { });
        Assert.True(import.Success);
        Assert.True(import.AssetCount > 0);
        Assert.All(import.ImportedAssets, asset => Assert.StartsWith(item.UePackagePath + "/", asset, StringComparison.OrdinalIgnoreCase));
    }

    [Fact(Timeout = 600000)]
    public async Task StaticMesh_Glb_Can_Be_Imported_Without_Materials_Property_Read()
    {
        var glbPath = GetOptionalPath(StaticMeshGlbEnv);
        var ueProject = GetOptionalPath(SampleUeProjectEnv);
        if (glbPath is null || ueProject is null)
        {
            return;
        }

        var item = PipelineService.CreateGlbItem(glbPath);
        var environment = PipelineService.CheckEnvironment(glbPath, item.WorkspaceRoot, null, ueProject, null);

        Assert.True(environment.Ok);

        var validation = await PipelineService.ValidateMaterialChainAsync(item, environment.BlenderPath!, _ => { });
        var materialized = await PipelineService.MaterializeAsync(item, environment.BlenderPath!, validation, _ => { });
        var import = await PipelineService.ImportToUeAsync(item, materialized, ueProject, environment.UeCmdPath!, _ => { });

        Assert.True(import.Success);
        Assert.True(import.AssetCount > 0);
        Assert.All(import.ImportedAssets, asset => Assert.StartsWith(item.UePackagePath + "/", asset, StringComparison.OrdinalIgnoreCase));
    }

    [Fact(Timeout = 600000)]
    public async Task Incomplete_Material_Chain_Is_Warning_And_Still_Materializes()
    {
        var sourceGlb = GetOptionalPath(SampleGlbEnv);
        var ueProject = GetOptionalPath(SampleUeProjectEnv);
        if (sourceGlb is null || ueProject is null)
        {
            return;
        }

        var environment = PipelineService.CheckEnvironment(sourceGlb, PipelineService.FindWorkspaceRoot(sourceGlb), null, ueProject, null);
        Assert.True(environment.Ok);

        var tempRoot = Path.Combine(Path.GetTempPath(), "GlbMaterialPipeline_Incomplete_" + Guid.NewGuid().ToString("N"));
        var tempGlb = Path.Combine(tempRoot, "Content", "Characters", "MissingJson", Path.GetFileName(sourceGlb));
        Directory.CreateDirectory(Path.GetDirectoryName(tempGlb)!);
        File.Copy(sourceGlb, tempGlb);

        try
        {
            var item = PipelineService.CreateGlbItem(tempGlb);
            var logs = new List<string>();
            var validation = await PipelineService.ValidateMaterialChainAsync(item, environment.BlenderPath!, logs.Add);

            Assert.False(validation.Complete);
            Assert.NotEmpty(validation.MissingJson);
            Assert.Contains(validation.Warnings, warning => warning.Contains("continue", StringComparison.OrdinalIgnoreCase));

            var materialized = await PipelineService.MaterializeAsync(item, environment.BlenderPath!, validation, logs.Add);
            Assert.True(File.Exists(materialized.OutputBlend));
            Assert.True(File.Exists(materialized.ExportGlb));
            Assert.Empty(materialized.Materials);
            Assert.Contains(logs, line => line.Contains("warning", StringComparison.OrdinalIgnoreCase)
                || line.Contains("missing", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
        }
    }

    private static string? GetOptionalPath(string envName)
    {
        var value = Environment.GetEnvironmentVariable(envName);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
