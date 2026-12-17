# Publish an external consumer from the local DevOps pack output without project references.
param(
    [Parameter(Mandatory)][string] $Packages,
    [Parameter(Mandatory)][string] $Output,
    [ValidateSet('net10.0', 'net11.0')][string] $Framework = 'net11.0'
)
$ErrorActionPreference = 'Stop'
$Packages = (Resolve-Path $Packages).Path
if (Test-Path $Output) { throw 'Choose a new consumer directory.' }
$root = (New-Item -ItemType Directory -Path $Output).FullName
$name = 'Rowles.LeanCorpus.Example.Orchard'
$module = 'LeanCorpus.OrchardCore.Search'
$archives = @(Get-ChildItem $Packages -Filter "$module.*.nupkg")
if ($archives.Count -ne 1) { throw "Expected exactly one $module package." }

$archive = [IO.Compression.ZipFile]::OpenRead($archives[0].FullName)
try {
    $reader = [IO.StreamReader]::new($archive.GetEntry("$module.nuspec").Open())
    try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $metadata = $nuspec.package.metadata
    if ($metadata.id -ne $module) { throw 'Unexpected module identity.' }
    $version = $metadata.version
    $core = $null
    foreach ($tfm in 'net10.0', 'net11.0') {
        $group = @($metadata.dependencies.group | Where-Object targetFramework -eq $tfm)
        if ($group.Count -ne 1) { throw "Missing dependency group for $tfm." }
        $pin = ($group.dependency | Where-Object id -eq LeanCorpus).version
        if ($pin -notmatch '^\[([0-9]+\.[0-9]+\.[0-9]+)\]$') { throw "Expected exact Core pin, got $pin." }
        if ($core -and $core -ne $Matches[1]) { throw 'Core versions differ between frameworks.' }
        $core = $Matches[1]
        foreach ($id in 'OrchardCore.Indexing', 'OrchardCore.Search', 'OrchardCore.Queries') {
            if (($group.dependency | Where-Object id -eq $id).version -ne '3.0.1') { throw "Unexpected $id version." }
        }
        foreach ($extension in 'xml', 'dll') {
            if (-not $archive.GetEntry("lib/$tfm/Rowles.$module.$extension")) { throw "Missing $extension for $tfm." }
        }
    }
} finally { $archive.Dispose() }

$feed = (New-Item -ItemType Directory -Path "$root/feed").FullName
foreach ($package in "$module.$version", "LeanCorpus.$core") {
    Copy-Item "$Packages/$package.nupkg" $feed
    if (-not (Test-Path "$Packages/$package.snupkg")) { throw "Missing symbols for $package." }
}
[xml]$project = Get-Content "$PSScriptRoot/$name.csproj" -Raw
$properties = $project.Project.PropertyGroup
$properties.TargetFramework = $Framework
# The repository supplies these through Directory.Build.props, which an external consumer does not see.
foreach ($property in @{ ImplicitUsings = 'enable'; Nullable = 'enable' }.GetEnumerator()) {
    $element = $project.CreateElement($property.Key)
    $element.InnerText = $property.Value
    [void]$properties.AppendChild($element)
}
$reference = $project.SelectSingleNode('//ProjectReference')
$dependency = $project.CreateElement('PackageReference')
$dependency.SetAttribute('Include', $module)
$dependency.SetAttribute('Version', "[$version]")
[void]$reference.ParentNode.ReplaceChild($dependency, $reference)
[xml]$versions = Get-Content "$PSScriptRoot/../../../Directory.Packages.props" -Raw
foreach ($item in $project.SelectNodes('//PackageReference')) {
    if ($item.Include -eq $module) { continue }
    $item.SetAttribute('Version', $versions.SelectSingleNode("//PackageVersion[@Include='$($item.Include)']").Version)
}
$project.Save("$root/$name.csproj")
Copy-Item "$PSScriptRoot/Program.cs" $root
Copy-Item "$PSScriptRoot/Recipes" $root -Recurse
# Clear inherited sources, take both LeanCorpus packages only from the local feed and use a
# private package cache, so a previously installed preview with the same version cannot leak in.
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="$module" />
      <package pattern="LeanCorpus" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
  <config>
    <add key="globalPackagesFolder" value="cache" />
  </config>
</configuration>
"@ | Set-Content "$root/nuget.config"
Push-Location $root
try {
    dotnet publish "$name.csproj" -c Release -o site
    if ($LASTEXITCODE) { throw 'External package consumer publish failed.' }
    $assets = Get-Content obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable
    if ($assets.libraries.Keys -match 'Lucene') { throw 'Unexpected Lucene dependency.' }
    foreach ($id in $module, 'LeanCorpus') {
        $v = if ($id -eq $module) { $version } else { $core }
        $library = $assets.libraries["$id/$v"]
        if ($library.type -ne 'package') { throw "Missing package $id/$v." }
        $hash = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes("$feed/$id.$v.nupkg")))
        if ($library.sha512 -cne $hash) { throw "Unexpected package contents for $id/$v." }
    }
    $assets.libraries.Keys | Sort-Object | ConvertTo-Json | Set-Content resolved.json
    Get-ChildItem site -Recurse -File -Filter *.dll | ForEach-Object { [IO.Path]::GetRelativePath($root, $_.FullName) } | Set-Content assemblies.txt
    node "$PSScriptRoot/verify.cjs" "$root/site"
    if ($LASTEXITCODE) { throw 'Browser verification failed.' }
} finally { Pop-Location }
