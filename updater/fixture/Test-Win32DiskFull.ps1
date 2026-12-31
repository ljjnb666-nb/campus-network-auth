# The disk is deliberately filled. Only run on a disposable GitHub-hosted VM.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $TestBinary,
    [Parameter(Mandatory)][string] $FixtureRoot,
    [Parameter(Mandatory)][string] $PackageA
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Disk exhaustion fixture requires a disposable GitHub-hosted runner'
}
$temp = (Resolve-Path -LiteralPath $env:RUNNER_TEMP).ProviderPath
$directory = (New-Item -ItemType Directory -Path (Join-Path $temp ("m10b-vhd-" + [Guid]::NewGuid().ToString('N')))).FullName
$image = Join-Path $directory 'disposable.vhd'
$script = Join-Path $directory 'create.txt'
if ((Test-Path -LiteralPath $image) -or $image -notmatch '^[A-Za-z]:\\[^"\r\n]+\.vhd$') {
    throw 'Expected a new VHD path on the runner'
}
"create vdisk file=""$image"" maximum=192 type=expandable" | Set-Content -LiteralPath $script -Encoding ASCII
$creator = Start-Process -FilePath "$env:SystemRoot\System32\diskpart.exe" -ArgumentList "/s ""$script""" -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput (Join-Path $directory 'diskpart.log')
if ($creator.ExitCode -ne 0 -or !(Test-Path -LiteralPath $image -PathType Leaf)) {
    Get-Content -LiteralPath (Join-Path $directory 'diskpart.log')
    throw 'Unable to create the disposable VHD'
}
try {
    Mount-DiskImage -ImagePath $image -StorageType VHD -Access ReadWrite -NoDriveLetter | Out-Null
    $mounted = Get-DiskImage -ImagePath $image -StorageType VHD
    $disks = @($mounted | Get-Disk)
    if (!$mounted.Attached -or $mounted.ImagePath -ne $image -or $disks.Count -ne 1 -or
        $disks[0].Size -ne 192MB -or $disks[0].IsBoot -or $disks[0].IsSystem -or $disks[0].PartitionStyle -ne 'RAW') {
        throw 'Disk identity or isolation checks failed'
    }
    $disk = Initialize-Disk -InputObject $disks[0] -PartitionStyle MBR -PassThru
    $partition = New-Partition -InputObject $disk -UseMaximumSize -AssignDriveLetter
    if ($partition.DiskNumber -ne $disks[0].Number -or $partition.DriveLetter -notmatch '^[A-Z]$' -or
        "$($partition.DriveLetter):" -eq $env:SystemDrive) {
        throw 'The allocated partition does not belong to the disposable disk'
    }
    Format-Volume -Partition $partition -FileSystem NTFS -NewFileSystemLabel 'CheZhiM10BTest' -Confirm:$false | Out-Null
    # A fresh NTFS data volume can grant modification to Authenticated Users.
    # Model the private install tree before copying any executable to the VHD.
    $target = Get-Partition -DriveLetter $partition.DriveLetter
    if ($target.DiskNumber -ne $disk.Number -or $target.PartitionNumber -ne $partition.PartitionNumber -or
        ($target | Get-Volume).FileSystemLabel -ne 'CheZhiM10BTest') {
        throw 'Disposable volume identity changed after formatting'
    }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.SetOwner($owner)
    foreach ($sid in @($owner, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'),
        [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath "$($partition.DriveLetter):\" -AclObject $acl
    $env:CHEZHI_TEST_DISK_FULL_VOLUME = "$($partition.DriveLetter):\"
    $env:CHEZHI_TEST_DISK_FULL_PACKAGE = $PackageA
    $env:CHEZHI_TEST_TRANSACTION_FIXTURE = $FixtureRoot
    & $TestBinary '-test.run=^TestHostedDiskFullDuringBackup$' '-test.v'
    if ($LASTEXITCODE -ne 0) { throw "Disk full fixture exited with $LASTEXITCODE" }
    $copy = Join-Path $env:CHEZHI_TEST_DISK_FULL_VOLUME 'installation-copy'
    Copy-Item -LiteralPath (Join-Path $FixtureRoot 'installation') -Destination $copy -Recurse
    & $TestBinary '-test.run=^TestHostedDiskFullDuringApply$' '-test.v'
    if ($LASTEXITCODE -ne 0) { throw "Native Velopack apply fixture exited with $LASTEXITCODE" }
} finally {
    Remove-Item Env:CHEZHI_TEST_DISK_FULL_VOLUME, Env:CHEZHI_TEST_DISK_FULL_PACKAGE, Env:CHEZHI_TEST_TRANSACTION_FIXTURE -ErrorAction SilentlyContinue
    if ((Get-DiskImage -ImagePath $image -StorageType VHD).Attached) {
        Dismount-DiskImage -ImagePath $image -StorageType VHD | Out-Null
    }
}
