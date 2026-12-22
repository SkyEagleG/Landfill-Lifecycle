# Building the Windows version

Use a licensed Windows installation of Cities Skylines II with its official modding toolchain, the .NET SDK supported by that toolchain, Node.js 18 or newer and npm. The reference game build for this test is 1.7.0f1. Check that CSII_TOOLPATH points to the directory with Mod.props and Mod.targets. Game files are supplied by the local installation.

Run in PowerShell from the repository root. Use fresh directories outside the game. Check the toolchain's LocalModsPath override before building to avoid deploying over an installed copy.

~~~powershell
$base = Join-Path $env:TEMP ("Landfill-" + [guid]::NewGuid())
$build = Join-Path $base 'build'
$stage = Join-Path $base 'windows'
New-Item -ItemType Directory -Path $build,$stage | Out-Null
npm.cmd --prefix ui ci
if ($LASTEXITCODE) { throw "Dependency installation failed" }
dotnet build LANDFILLLIFECYCLE/LANDFILLLIFECYCLE.csproj -c Release "-p:LocalModsPath=$base/local/" "-p:OutDir=$build/"
if ($LASTEXITCODE) { throw "Build failed" }
foreach ($name in 'LANDFILLLIFECYCLE.css','LANDFILLLIFECYCLE.dll','LANDFILLLIFECYCLE.mjs','LANDFILLLIFECYCLE.mjs.LICENSE.txt','LICENSE','NOTICE.md','React-LICENSE.txt') {
    Copy-Item -LiteralPath (Join-Path $build $name) -Destination $stage -ErrorAction Stop
}
node PrepareWindows.cjs $build $stage
if ($LASTEXITCODE) { throw "Windows staging failed" }
Get-ChildItem $stage -File | Get-FileHash
~~~

The project builds the interface and copies the notices. PrepareWindows.cjs removes the local directory from the native Windows DLL's debug reference and verifies executable sections. If the native compiler output differs, inspect the new format before packaging. Expect eight files. Exclude debug symbols, game libraries, configuration files and other build products. Use one installed copy and test with a separate city save. These steps do not publish a mod.