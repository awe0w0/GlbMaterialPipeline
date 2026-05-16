@echo off
setlocal
dotnet publish "%~dp0GlbMaterialPipeline\GlbMaterialPipeline.csproj" -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0publish\GlbMaterialPipeline"
