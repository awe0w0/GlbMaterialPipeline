# GlbMaterialPipeline

`GlbMaterialPipeline` 是一个基于 Windows Forms 的工具，用来把原始 GLB 角色资源整理成可导入 Unreal Engine 的内容。它把资源链检查、Blender 上材质、以及 Unreal 导入串成了一条可重复执行的流程，同时支持单文件和批量处理。

## 功能简介

- 在界面中检查当前 Blender 和 Unreal 环境
- 从工具内启动 Blender 和 Unreal
- 选择单个 GLB，或遍历文件夹批量发现全部 GLB
- 用滚动列表显示当前选中的 GLB
- 检查每个 GLB 所需的材质 JSON 和贴图资源链
- 资源链不完整时只记为 warning，流程可继续执行
- 根据 GLB 同目录或邻近目录中的 JSON 描述，在 Blender 内自动上材质
- 将上好材质后的 GLB 重新导出回原始目录
- 按原始 `Content` 目录结构导入 Unreal Engine，不额外生成多余层级
- 在长任务执行期间显示实时日志和进度

## 仓库结构

- `GlbMaterialPipeline/`：主 WinForms 应用
- `GlbMaterialPipeline.Tests/`：测试项目
- `GlbMaterialPipelineSolution.sln`：解决方案入口
- `build_single_exe.cmd`：生成单文件自包含 EXE 的辅助脚本

## 环境要求

- Windows 10 或 Windows 11
- .NET 9 SDK
- Blender 4.3 或更高版本
- Unreal Engine 5
- 目标 UE 工程启用了 Python Script Plugin
- 可用的 `UnrealEditor.exe` 和 `UnrealEditor-Cmd.exe`

## 构建方式

构建整个解决方案：

```powershell
dotnet build .\GlbMaterialPipelineSolution.sln
```

生成自包含单 EXE：

```powershell
.\build_single_exe.cmd
```

发布产物会输出到 `publish\GlbMaterialPipeline\`。

## 使用方法

1. 启动程序。
2. 设置工作区根目录、Blender 路径、UE 工程路径和 UE 编辑器路径。
3. 选择单个 GLB，或扫描文件夹加入多个 GLB。
4. 通过操作区执行资源检查、Blender 上材质、导入 UE，或一键全流程。
5. 在日志区查看详细输出、warning 和进度。

程序会把生成的 `.blend`、处理后的 `.glb` 和报告文件放回原始 GLB 所在目录。导入 Unreal 时的目标路径也从原始 `Content` 目录自动推导，不会额外新建无关目录层级。

## 测试

运行测试：

```powershell
dotnet test .\GlbMaterialPipelineSolution.sln
```

其中和真实 Blender、UE、样例资产相关的集成测试是可选的，只有在设置以下环境变量时才会启用：

- `GLB_PIPELINE_SAMPLE_GLB`
- `GLB_PIPELINE_SAMPLE_UEPROJECT`
- `GLB_PIPELINE_STATICMESH_GLB`

如果没有设置这些环境变量，仓库中的可移植测试仍然可以正常构建和执行，而依赖本地资产环境的测试会提前退出，以保证项目在其他机器上拉取后依然可以复现构建。

## 说明

- 本仓库不包含 Blender、Unreal Engine，也不包含任何第三方 GLB、贴图或 JSON 资产内容。
- 这些外部工具和资源仍然受它们各自的许可证和使用条款约束。

## 开源协议

本项目采用 MIT License，详见 [LICENSE](LICENSE)。
