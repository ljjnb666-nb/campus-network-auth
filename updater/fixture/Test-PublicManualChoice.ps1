$ErrorActionPreference='Stop'
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$dir=Join-Path ([IO.Path]::GetTempPath()) ('chezhi-manual-'+[Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $dir)
Push-Location $dir
try {
    & $csc /nologo /out:CheZhi.Update.exe "$PSScriptRoot\PublicManualStub.cs"
    if($LASTEXITCODE){throw 'Stub compile'}
    $pin=(Get-FileHash CheZhi.Update.exe).Hash
    "internal static class UpdateBuildInfo { internal const string Version=""1.0.8"",HelperHash=""$pin""; }" | Set-Content Stamp.cs -Encoding utf8
    $repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
    $updateSources=(Import-PowerShellDataFile (Join-Path $repo 'desktop/Sources.psd1')).Updater |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $repo $_)).Path }
    & $csc /nologo /platform:x64 /out:Choice.exe '/define:CHEZHI_LICENSED,CHEZHI_PUBLIC_FIRST_INSTALL,CHEZHI_DESKTOP_HANDOFF,CHEZHI_UPDATE_FIXTURE' /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll Stamp.cs $updateSources "$PSScriptRoot\PublicManualChoiceFixture.cs"
    if($LASTEXITCODE){throw 'Fixture compile'}
    & .\Choice.exe
    if($LASTEXITCODE){throw 'Manual choice fixture failed'}
} finally {
    Pop-Location
    if((Resolve-Path -LiteralPath $dir).Path -eq $dir -and (Split-Path $dir -Leaf) -match '^chezhi-manual-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $dir -Recurse -Force
    }
}
