$ErrorActionPreference = "Stop"

$workspace = Split-Path -Parent $PSScriptRoot
$projectDir = Join-Path $workspace "PixelSigma"
$publishDir = Join-Path $projectDir "publish\win-x64"
$outputDir = Join-Path $PSScriptRoot "Output"
$appMsi = Join-Path $outputDir "PixelSigma.msi"
$bundleExe = Join-Path $outputDir "PixelSigma-Setup.exe"
$gameMaxMsi = Join-Path $workspace "GAMEMAX.msi"
$appWxs = Join-Path $PSScriptRoot "PixelSigma.wxs"
$bundleWxs = Join-Path $PSScriptRoot "Bundle.wxs"
$balExtension = Join-Path $workspace ".wix\extensions\WixToolset.Bal.wixext\5.0.2\wixext5\WixToolset.BootstrapperApplications.wixext.dll"
$winUsbInf = Join-Path $PSScriptRoot "PixelSigmaWinUSB.inf"
$winUsbCdf = Join-Path $PSScriptRoot "PixelSigmaWinUSB.cdf"
$customActionDir = Join-Path $PSScriptRoot "CustomAction"
$customActionCpp = Join-Path $customActionDir "WinUsbCustomAction.cpp"
$customActionDll = Join-Path $customActionDir "WinUsbCustomAction.dll"

function Get-StableId([string] $value) {
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($value.ToLowerInvariant())
        return ([BitConverter]::ToString($sha256.ComputeHash($bytes)).Replace("-", "")).ToLowerInvariant()
    }
    finally {
        $sha256.Dispose()
    }
}

function Escape-Xml([string] $value) {
    return [System.Security.SecurityElement]::Escape($value)
}

function Get-DirectoryTree([string[]] $relativeFiles) {
    $directories = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)

    foreach ($relativeFile in $relativeFiles) {
        $directory = [System.IO.Path]::GetDirectoryName($relativeFile)
        while (-not [string]::IsNullOrEmpty($directory)) {
            [void] $directories.Add($directory)
            $directory = [System.IO.Path]::GetDirectoryName($directory)
        }
    }

    return $directories
}

function Write-DirectoryNodes(
    [System.Text.StringBuilder] $builder,
    [string] $parent,
    [System.Collections.Generic.HashSet[string]] $directories,
    [int] $indent) {

    $children = @($directories | Where-Object {
        $candidateParent = [System.IO.Path]::GetDirectoryName($_)
        if ([string]::IsNullOrEmpty($parent)) {
            [string]::IsNullOrEmpty($candidateParent)
        }
        else {
            $candidateParent.Equals($parent, [System.StringComparison]::OrdinalIgnoreCase)
        }
    } | Sort-Object)

    foreach ($child in $children) {
        $id = "dir_" + (Get-StableId $child)
        $name = [System.IO.Path]::GetFileName($child)
        [void] $builder.Append((' ' * $indent) + "<Directory Id=`"$id`" Name=`"$name`">")
        [void] $builder.AppendLine()
        Write-DirectoryNodes $builder $child $directories ($indent + 2)
        [void] $builder.Append((' ' * $indent) + "</Directory>")
        [void] $builder.AppendLine()
    }
}

if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw "WiX Toolset no está disponible. Instala 'dotnet tool install --global wix --version 5.*'."
}

$includeGameMax = Test-Path $gameMaxMsi -PathType Leaf

New-Item -ItemType Directory -Force -Path $outputDir | Out-Null

Write-Host "Publicando aplicación self-contained..."
& dotnet publish (Join-Path $projectDir "PixelSigma.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish falló."
}

if (-not (Test-Path (Join-Path $publishDir "PixelSigma.exe") -PathType Leaf)) {
    throw "La publicación no produjo PixelSigma.exe."
}

Write-Host "Compilando acción personalizada WinUSB..."
$vcVars = Get-ChildItem 'C:\Program Files (x86)\Microsoft Visual Studio' `
    -Filter vcvars64.bat `
    -Recurse `
    -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $vcVars) {
    throw "No se encontró vcvars64.bat."
}

$buildCommand = 'call "' + $vcVars + '" && cd /d "' + $customActionDir +
    '" && cl.exe /nologo /LD /O2 /W4 /EHsc /DUNICODE /D_UNICODE ' +
    '/Fe:WinUsbCustomAction.dll WinUsbCustomAction.cpp /link /DLL msi.lib shell32.lib ole32.lib'
& $env:ComSpec /d /s /c $buildCommand
if ($LASTEXITCODE -ne 0) {
    throw "La compilación de WinUsbCustomAction.dll falló."
}

Remove-Item (Join-Path $customActionDir "WinUsbCustomAction.obj") -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $customActionDir "WinUsbCustomAction.exp") -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $customActionDir "WinUsbCustomAction.lib") -Force -ErrorAction SilentlyContinue

$signingDir = Join-Path $PSScriptRoot "Signing"
$signingPfx = Join-Path $signingDir "PixelSigmaWinUSB.pfx"
$signingCert = Join-Path $signingDir "PixelSigmaWinUSB.cer"
$signingCat = Join-Path $signingDir "PixelSigmaWinUSB.cat"
$signingPassword = [Environment]::GetEnvironmentVariable("PIXELSIGMA_SIGNING_PASSWORD")
if ([string]::IsNullOrWhiteSpace($signingPassword)) {
    throw "Define PIXELSIGMA_SIGNING_PASSWORD antes de crear el instalador."
}

if (-not (Test-Path $winUsbCdf -PathType Leaf)) {
    throw "No se encontró PixelSigmaWinUSB.cdf."
}

$windowsKitsBin = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
$makeCat = Get-ChildItem $windowsKitsBin -Filter makecat.exe -Recurse -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName
$signTool = Get-ChildItem $windowsKitsBin -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $makeCat -or -not $signTool) {
    throw "Se requieren makecat.exe y signtool.exe del Windows SDK."
}

New-Item -ItemType Directory -Force -Path $signingDir | Out-Null
Copy-Item $winUsbInf $signingDir -Force
Copy-Item $winUsbCdf $signingDir -Force

$driverCert = New-SelfSignedCertificate `
    -CertStoreLocation "Cert:\CurrentUser\My" `
    -Subject "CN=PixelSigma Driver" `
    -Type CodeSigningCert `
    -KeyAlgorithm RSA `
    -KeyLength 2048 `
    -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddYears(10) `
    -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3")

try {
    $securePassword = ConvertTo-SecureString $signingPassword -AsPlainText -Force
    Export-PfxCertificate -Cert $driverCert -FilePath $signingPfx -Password $securePassword | Out-Null
    Export-Certificate -Cert $driverCert -FilePath $signingCert | Out-Null

    Push-Location $signingDir
    try {
        & $makeCat "PixelSigmaWinUSB.cdf"
        if ($LASTEXITCODE -ne 0) {
            throw "makecat.exe falló."
        }

        & $signTool sign /fd SHA256 /f $signingPfx /p $signingPassword "PixelSigmaWinUSB.cat"
        if ($LASTEXITCODE -ne 0) {
            throw "signtool.exe falló."
        }
    }
    finally {
        Pop-Location
    }
}
finally {
    Remove-Item "Cert:\CurrentUser\My\$($driverCert.Thumbprint)" -Force -ErrorAction SilentlyContinue
}

Copy-Item $winUsbInf (Join-Path $publishDir "PixelSigmaWinUSB.inf") -Force
Copy-Item $signingCat (Join-Path $publishDir "PixelSigmaWinUSB.cat") -Force
Copy-Item $signingCert (Join-Path $publishDir "PixelSigmaWinUSB.cer") -Force

Remove-Item $signingDir -Recurse -Force

$relativeFiles = @(
    Get-ChildItem $publishDir -Recurse -File |
        ForEach-Object {
            $_.FullName.Substring($publishDir.Length).TrimStart('\')
        } |
        Where-Object { $_ -ne "PixelSigma.exe" } |
        Sort-Object
)

$directories = Get-DirectoryTree $relativeFiles
$source = [System.Text.StringBuilder]::new()
[void] $source.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void] $source.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void] $source.AppendLine('  <Package')
[void] $source.AppendLine('    Name="PixelSigma"')
[void] $source.AppendLine('    Manufacturer="PixelSigma"')
[void] $source.AppendLine('    Version="1.0.0"')
[void] $source.AppendLine('    UpgradeCode="3A6E9F9B-5B7D-4F62-8D4F-7B4B0B5D4A42"')
[void] $source.AppendLine('    Scope="perMachine">')
[void] $source.AppendLine('    <MajorUpgrade DowngradeErrorMessage="Una versión más reciente ya está instalada." />')
[void] $source.AppendLine('    <MediaTemplate EmbedCab="yes" CompressionLevel="high" />')
[void] $source.AppendLine('    <Property Id="ARPPRODUCTICON" Value="AppIcon" />')
[void] $source.AppendLine('    <Icon Id="AppIcon" SourceFile="$(var.ProjectDir)\Assets\PixelSigmaLogo.ico" />')
[void] $source.AppendLine('    <Binary Id="WinUsbCustomAction" SourceFile="$(var.CustomActionDir)\WinUsbCustomAction.dll" />')
[void] $source.AppendLine('    <StandardDirectory Id="ProgramMenuFolder">')
[void] $source.AppendLine('      <Component Id="AppShortcut" Guid="*">')
[void] $source.AppendLine('        <RegistryValue Root="HKCU" Key="Software\PixelSigma" Name="Shortcut" Value="1" Type="integer" KeyPath="yes" />')
[void] $source.AppendLine('        <Shortcut Id="AppShortcut" Directory="ProgramMenuFolder" Name="PixelSigma" Target="[INSTALLFOLDER]PixelSigma.exe" WorkingDirectory="INSTALLFOLDER" Icon="AppIcon" />')
[void] $source.AppendLine('      </Component>')
[void] $source.AppendLine('    </StandardDirectory>')
[void] $source.AppendLine('    <StandardDirectory Id="ProgramFiles64Folder">')
[void] $source.AppendLine('      <Directory Id="INSTALLFOLDER" Name="PixelSigma">')
[void] $source.AppendLine('        <Component Id="MainExecutable" Guid="*">')
[void] $source.AppendLine('          <File Id="PixelSigmaExe" Source="$(var.PublishDir)\PixelSigma.exe" KeyPath="yes" />')
[void] $source.AppendLine('          <RemoveFolder Id="RemoveAppFolder" Directory="INSTALLFOLDER" On="uninstall" />')
[void] $source.AppendLine('        </Component>')
[void] $source.AppendLine('      </Directory>')
[void] $source.AppendLine('    </StandardDirectory>')
[void] $source.AppendLine('    <Feature Id="Main" Title="PixelSigma" Level="1">')
[void] $source.AppendLine('      <ComponentRef Id="MainExecutable" />')
[void] $source.AppendLine('      <ComponentRef Id="AppShortcut" />')
[void] $source.AppendLine('      <ComponentGroupRef Id="AppFiles" />')
[void] $source.AppendLine('    </Feature>')
[void] $source.AppendLine('    <CustomAction Id="SetCreateDesktopShortcut" Property="CreateDesktopShortcut" Value="[INSTALLFOLDER]" />')
[void] $source.AppendLine('    <CustomAction')
[void] $source.AppendLine('      Id="CreateDesktopShortcut"')
[void] $source.AppendLine('      BinaryRef="WinUsbCustomAction"')
[void] $source.AppendLine('      DllEntry="CreateDesktopShortcut"')
[void] $source.AppendLine('      Execute="deferred"')
[void] $source.AppendLine('      Impersonate="yes"')
[void] $source.AppendLine('      Return="check" />')
[void] $source.AppendLine('    <CustomAction Id="SetRemoveDesktopShortcut" Property="RemoveDesktopShortcut" Value="[INSTALLFOLDER]" />')
[void] $source.AppendLine('    <CustomAction')
[void] $source.AppendLine('      Id="RemoveDesktopShortcut"')
[void] $source.AppendLine('      BinaryRef="WinUsbCustomAction"')
[void] $source.AppendLine('      DllEntry="RemoveDesktopShortcut"')
[void] $source.AppendLine('      Execute="deferred"')
[void] $source.AppendLine('      Impersonate="yes"')
[void] $source.AppendLine('      Return="check" />')
[void] $source.AppendLine('    <CustomAction Id="SetInstallWinUsb" Property="InstallWinUsb" Value="[INSTALLFOLDER]" />')
[void] $source.AppendLine('    <CustomAction')
[void] $source.AppendLine('      Id="InstallWinUsb"')
[void] $source.AppendLine('      BinaryRef="WinUsbCustomAction"')
[void] $source.AppendLine('      DllEntry="InstallWinUsb"')
[void] $source.AppendLine('      Execute="deferred"')
[void] $source.AppendLine('      Impersonate="no"')
[void] $source.AppendLine('      Return="check" />')
[void] $source.AppendLine('    <InstallExecuteSequence>')
[void] $source.AppendLine('      <Custom Action="SetCreateDesktopShortcut" Before="CreateDesktopShortcut" />')
[void] $source.AppendLine('      <Custom Action="CreateDesktopShortcut" After="InstallFiles" />')
[void] $source.AppendLine('      <Custom Action="SetRemoveDesktopShortcut" Before="RemoveDesktopShortcut" />')
[void] $source.AppendLine('      <Custom Action="RemoveDesktopShortcut" Before="RemoveFiles" Condition="REMOVE=&quot;ALL&quot;" />')
[void] $source.AppendLine('      <Custom Action="SetInstallWinUsb" Before="InstallWinUsb" />')
[void] $source.AppendLine('      <Custom Action="InstallWinUsb" Before="InstallFinalize" />')
[void] $source.AppendLine('    </InstallExecuteSequence>')
[void] $source.AppendLine('  </Package>')
[void] $source.AppendLine()
[void] $source.AppendLine('  <Fragment>')
[void] $source.AppendLine('    <DirectoryRef Id="INSTALLFOLDER">')
Write-DirectoryNodes $source "" $directories 8
[void] $source.AppendLine('    </DirectoryRef>')
[void] $source.AppendLine('  </Fragment>')
[void] $source.AppendLine()
[void] $source.AppendLine('  <Fragment>')
[void] $source.AppendLine('    <ComponentGroup Id="AppFiles">')

foreach ($relativeFile in $relativeFiles) {
    $fileHash = Get-StableId $relativeFile
    $directory = [System.IO.Path]::GetDirectoryName($relativeFile)
    $directoryId = if ([string]::IsNullOrEmpty($directory)) {
        "INSTALLFOLDER"
    }
    else {
        "dir_" + (Get-StableId $directory)
    }
    $escapedFile = Escape-Xml $relativeFile
    [void] $source.AppendLine("      <Component Id=`"cmp_$fileHash`" Directory=`"$directoryId`" Guid=`"*`">")
    $fileId = "fil_$fileHash"
    [void] $source.AppendLine("        <File Id=`"$fileId`" Source=`"`$(var.PublishDir)\$escapedFile`" KeyPath=`"yes`" />")
    [void] $source.AppendLine("      </Component>")
}

[void] $source.AppendLine('    </ComponentGroup>')
[void] $source.AppendLine('  </Fragment>')
[void] $source.AppendLine('</Wix>')
[System.IO.File]::WriteAllText($appWxs, $source.ToString(), [System.Text.UTF8Encoding]::new($false))

$gameMaxPackage = if ($includeGameMax) {
    @'
      <MsiPackage
        Id="GameMaxDriver"
        SourceFile="$(var.GameMaxMsi)"
        Vital="yes"
        DisplayInternalUI="yes" />
'@
}
else {
    ""
}

$bundleSource = @"
<?xml version="1.0" encoding="utf-8"?>
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"
     xmlns:bal="http://wixtoolset.org/schemas/v4/wxs/bal">
  <Bundle
    Name="PixelSigma"
    Manufacturer="PixelSigma"
    Version="1.0.0"
    UpgradeCode="93C7EBA6-6E01-45AD-94C7-4A53FD209153"
    IconSourceFile="`$(var.ProjectDir)\Assets\PixelSigmaLogo.ico">
    <BootstrapperApplication>
      <bal:WixStandardBootstrapperApplication
        LicenseUrl=""
        Theme="hyperlinkLicense"
        LogoFile="`$(var.ProjectDir)\Assets\PixelSigmaLogo.png" />
    </BootstrapperApplication>
    <Chain>
      <MsiPackage
        Id="PixelSigma"
        SourceFile="`$(var.AppMsi)"
        Vital="yes" />
$gameMaxPackage
    </Chain>
  </Bundle>
</Wix>
"@
[System.IO.File]::WriteAllText($bundleWxs, $bundleSource, [System.Text.UTF8Encoding]::new($false))

Write-Host "Añadiendo extensión WiX..."
& wix extension add WixToolset.Bal.wixext/5.0.2
if ($LASTEXITCODE -ne 0) {
    throw "No se pudo añadir WixToolset.Bal.wixext."
}

Write-Host "Construyendo MSI..."
& wix build `
    -arch x64 `
    -d "PublishDir=$publishDir" `
    -d "ProjectDir=$projectDir" `
    -d "CustomActionDir=$customActionDir" `
    -o $appMsi `
    $appWxs
if ($LASTEXITCODE -ne 0) {
    throw "No se pudo construir PixelSigma.msi."
}

Write-Host "Construyendo instalador EXE..."
$bundleArguments = @(
    "-ext", $balExtension,
    "-arch", "x64",
    "-d", "AppMsi=$appMsi",
    "-d", "ProjectDir=$projectDir"
)
if ($includeGameMax) {
    $bundleArguments += @("-d", "GameMaxMsi=$gameMaxMsi")
}
$bundleArguments += @("-o", $bundleExe, $bundleWxs)
& wix build @bundleArguments
if ($LASTEXITCODE -ne 0) {
    throw "No se pudo construir PixelSigma-Setup.exe."
}

Write-Host ""
Write-Host "Instalador creado:"
Write-Host $bundleExe
Write-Host ""
Write-Host "MSI interno:"
Write-Host $appMsi
