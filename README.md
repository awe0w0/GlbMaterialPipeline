# GlbMaterialPipeline

`GlbMaterialPipeline` is a Windows Forms tool for turning raw GLB character assets into Unreal Engine-ready content. It automates resource-chain validation, Blender-based material assignment, and Unreal import, with support for both single-file and batch workflows.

## Features

- Inspect the current Blender and Unreal environment from the UI
- Start Blender and Unreal from the tool
- Select a single GLB or batch-discover all GLBs under a folder
- Display the current GLB selection in a scrollable list
- Validate the material JSON and texture dependency chain for each GLB
- Treat incomplete material chains as warnings so the pipeline can continue
- Apply materials in Blender using nearby JSON material description files
- Export the materialized GLB back into the original source directory
- Import the processed GLB into Unreal Engine using the original `Content` folder structure
- Show live logs and progress during long-running tasks

## Repository Layout

- `GlbMaterialPipeline/`: main WinForms application
- `GlbMaterialPipeline.Tests/`: tests
- `GlbMaterialPipelineSolution.sln`: solution entry point
- `build_single_exe.cmd`: helper script for a self-contained single-file Windows build

## Requirements

- Windows 10 or Windows 11
- .NET 9 SDK
- Blender 4.3 or newer
- Unreal Engine 5 with `UnrealEditor.exe`, `UnrealEditor-Cmd.exe`, and the Python Script Plugin enabled in the target project

## Build

Build the solution:

```powershell
dotnet build .\GlbMaterialPipelineSolution.sln
```

Create a self-contained single EXE:

```powershell
.\build_single_exe.cmd
```

The publish script writes the packaged executable to `publish\GlbMaterialPipeline\`.

## Usage

1. Launch the app.
2. Set the workspace root, Blender path, Unreal project, and Unreal editor path.
3. Add one GLB or scan a folder for all GLBs.
4. Run resource validation, materialization, Unreal import, or the full pipeline from the action panel.
5. Watch detailed progress and warnings in the log pane.

The tool keeps generated `.blend`, processed `.glb`, and report files next to the original GLB. Unreal import paths are derived from the original `Content` directory and do not create extra folder levels.

## Tests

Run the test project with:

```powershell
dotnet test .\GlbMaterialPipelineSolution.sln
```

The integration-style tests are optional and become active only when these environment variables are provided:

- `GLB_PIPELINE_SAMPLE_GLB`
- `GLB_PIPELINE_SAMPLE_UEPROJECT`
- `GLB_PIPELINE_STATICMESH_GLB`

Without those variables, the portable tests still build and the environment-dependent tests exit early so the repository remains reproducible on machines that do not have the original asset set.

## Notes

- Blender, Unreal Engine, and any third-party GLB, texture, or JSON asset content are not included in this repository.
- Those external tools and assets remain subject to their own licenses and terms of use.

## License

This project is licensed under the MIT License. See [LICENSE](LICENSE).
