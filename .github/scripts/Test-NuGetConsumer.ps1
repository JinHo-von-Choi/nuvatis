param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][string] $Version
)

$ErrorActionPreference = 'Stop'
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
$sample = Join-Path $PSScriptRoot '../../samples/NuVatis.Sample'
[xml] $versions = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../Directory.Packages.props') -Raw
$dapperVersion = ($versions.SelectSingleNode("/Project/ItemGroup/PackageVersion[@Include='Dapper']")).Version
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("nuvatis-consumer-" + [guid]::NewGuid())
New-Item -Path $work -ItemType Directory | Out-Null

Push-Location $work
try {
    Copy-Item -LiteralPath "$sample/Program.cs","$sample/Models","$sample/Reports" -Recurse -Destination $work
    $escapedFeed = [System.Security.SecurityElement]::Escape($feed)
    @"
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="$escapedFeed" />
    <add key="NuGet" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="NuVatis.*" /></packageSource>
    <packageSource key="NuGet"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath NuGet.Config
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <WarningsAsErrors>CS8032;CS8784;CS8785;CS9057</WarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="NuVatis.Core" Version="[$Version]" />
    <PackageReference Include="NuVatis.Testing" Version="[$Version]" />
    <PackageReference Include="NuVatis.Generators" Version="[$Version]" />
    <PackageReference Include="Dapper" Version="$dapperVersion" />
    <PackageReference Include="Microsoft.Data.Sqlite" Version="8.*" />
    <AdditionalFiles Include="Reports/RevenueMapper.xml" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath Consumer.csproj

    foreach ($sdk in @('8.0.100', '11.0.100')) {
        @{ sdk = @{ version = $sdk; rollForward = 'latestFeature'; allowPrerelease = $false } } |
            ConvertTo-Json | Set-Content -LiteralPath global.json
        dotnet --version
        if ($LASTEXITCODE -ne 0) { throw "SDK $sdk is unavailable." }
        dotnet run --project Consumer.csproj -c Release --disable-build-servers "-p:RestorePackagesPath=$work/packages" -p:UseSharedCompilation=false -- --complex-query
        if ($LASTEXITCODE -ne 0) { throw "The NuGet consumer failed on SDK $sdk." }
        dotnet clean Consumer.csproj -c Release --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw "Could not clean the consumer build for SDK $sdk." }
    }
} finally {
    Pop-Location
    Remove-Item -LiteralPath $work -Recurse -Force
}
