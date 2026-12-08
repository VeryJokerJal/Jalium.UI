param(
    [Parameter(Mandatory = $true)] [string] $Framework,
    [Parameter(Mandatory = $true)] [string] $BuildToolsVersion
)

$ErrorActionPreference = 'Stop'
$feed = "$env:RUNNER_TEMP/packages"
$config = "$env:RUNNER_TEMP/consumer-NuGet.config"
@"
<configuration>
  <packageSources>
    <clear />
    <add key="release" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="release"><package pattern="Jalium.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config

$project = 'Jalium.UI/tests/Jalium.UI.NuGetTest.Android/Jalium.UI.NuGetTest.Android.csproj'
$buildTools = "$env:ANDROID_HOME/build-tools/$BuildToolsVersion"
$properties = @(
    "-p:JaliumConsumerTargetFramework=$Framework"
    "-p:JaliumPackageVersion=$env:RELEASE_VERSION"
    "-p:RestoreConfigFile=$config"
    "-p:RestorePackagesPath=$env:RUNNER_TEMP/consumer-nuget"
    "-p:JavaSdkDirectory=$env:JAVA_HOME"
    "-p:AndroidSdkDirectory=$env:ANDROID_HOME"
    '-p:AndroidPackageFormats=apk'
    '-p:AndroidKeyStore=false'
    '-p:GeneratePackageOnBuild=false'
)

$abis = [ordered]@{ 'android-arm64' = 'arm64-v8a'; 'android-x64' = 'x86_64' }
foreach ($rid in $abis.Keys) {
    $output = "$env:RUNNER_TEMP/consumer-$rid"
    dotnet publish $project -c Release -r $rid -m:1 "-p:JaliumBuildRoot=$env:RUNNER_TEMP/consumer-build-$rid" -o $output @properties
    if ($LASTEXITCODE -ne 0) { throw "Android NuGet consumer failed for $Framework/$rid" }

    $apk = @(Get-ChildItem -LiteralPath $output -Filter '*-Signed.apk')
    if ($apk.Count -ne 1) { throw "Expected one signed APK for $Framework/$rid" }
    & "$buildTools/apksigner.bat" verify --verbose $apk[0].FullName
    if ($LASTEXITCODE -ne 0) { throw "APK signature invalid for $rid" }
    & "$buildTools/zipalign.exe" -c -P 16 -v 4 $apk[0].FullName
    if ($LASTEXITCODE -ne 0) { throw "APK alignment invalid for $rid" }

    @'
import sys
import zipfile

_, apk, abi = sys.argv
with zipfile.ZipFile(apk) as archive:
    names = set(archive.namelist())
assert {name.split('/')[1] for name in names if name.startswith('lib/') and name.endswith('.so')} == {abi}
for library in ('core', 'platform', 'media.core', 'media', 'text', 'vulkan', 'software'):
    assert f'lib/{abi}/libjalium.native.{library}.so' in names, library
'@ | python - $apk[0].FullName $abis[$rid]
    if ($LASTEXITCODE -ne 0) { throw "APK native payload invalid for $rid" }
}
