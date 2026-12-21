# Only for an empty disposable offline Windows Sandbox. Run once and destroy
# the guest after collecting stdout, including after the owner-loss case.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$HostSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ObserverSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$HandoffSha256
)
$ErrorActionPreference='Stop'
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
$admin=[Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$inSandbox=$env:USERNAME -eq 'WDAGUtilityAccount' -and $env:USERPROFILE -ieq 'C:\Users\WDAGUtilityAccount' -and $PSScriptRoot -ieq 'C:\Qualification' -and (Test-Path -LiteralPath C:\Results -PathType Container)
$registered=@('Cerebral','CerebralWorker','Cortex'|Where-Object {Test-Path -LiteralPath "HKLM:\SOFTWARE\Pegasus\$_"})
if(!$inSandbox -or !$admin -or $registered.Count -or
    $identity.Name.Split('\')[-1] -ne 'WDAGUtilityAccount' -or
    $env:SystemDrive -ine 'C:' -or
    (Test-Path -LiteralPath 'C:\Program Files\PegasusHandoffFixture')){throw 'Clean administrator guest required.'}

function Note([string]$action,[object]$value){
    [ordered]@{test=$action;result=$value}|ConvertTo-Json -Compress
}

function Match-File([string]$path,[string]$digest){
    if((Get-FileHash -LiteralPath $path).Hash -ine $digest){throw 'Fixture image mismatch.'}
}

function Test-ProtectedLoad {
    if($registered.Count -ne 0 -or $identity.Name.Split('\')[-1] -ne 'WDAGUtilityAccount'){throw 'guest-only'}
    $dest='C:\Program Files\PegasusFixture'
    if(Test-Path -LiteralPath $dest){throw 'fresh-only'}
    [void](New-Item -ItemType Directory -Path $dest)
    foreach($row in @(@('BootstrapIntegrityHost',$HostSha256),@('BootstrapGuestObserver',$ObserverSha256))){
        $file=Join-Path $dest ($row[0]+'.exe')
        [IO.File]::Copy((Join-Path $PSScriptRoot ($row[0]+'.exe')),$file,$false)
        Match-File $file $row[1]
    }
    [void][Reflection.Assembly]::LoadFrom("$dest\BootstrapGuestObserver.exe")
    $name='PgsCheck'+[Guid]::NewGuid().ToString('N').Substring(0,8)
    $secret=[Security.SecureString]::new()
    $bytes=New-Object byte[] 32
    $rng=[Security.Cryptography.RandomNumberGenerator]::Create()
    $account=$null
    try{
        $rng.GetBytes($bytes)
        foreach($char in 'a!Z7'.ToCharArray()){$secret.AppendChar($char)}
        foreach($i in $bytes){$secret.AppendChar([char](35+([int]$i % 85)))}
        $secret.MakeReadOnly()
        $account=New-LocalUser -Name $name -Password $secret -UserMayNotChangePassword
        $group=Get-LocalGroup -SID 'S-1-5-32-545'
        if(!(Get-LocalGroupMember -Group $group|Where-Object {$_.SID -eq $account.SID})){Add-LocalGroupMember -Group $group -Member $account}
        Note 'temporary-standard' $true
        try{
            $receipt=[BootstrapGuestObserver]::Test($name,$secret)
            Note 'result' ([string]$receipt)
        }catch{
            $inner=$_.Exception.GetBaseException()
            if($inner -is [IO.InvalidDataException] -and $inner.Message -match '^[ A-Za-z0-9-]{1,100}$'){Note 'refused' $inner.Message}
            if($inner -is [ComponentModel.Win32Exception]){Note 'win32' $inner.NativeErrorCode}
            Note 'failure' $inner.GetType().Name
            throw
        }
    }finally{
        [Array]::Clear($bytes,0,$bytes.Length)
        $rng.Dispose()
        $secret.Dispose()
        if($null -ne $account -and $account.Name -ceq $name -and (Get-LocalUser -SID $account.SID).Name -ceq $name){
            Remove-LocalUser -SID $account.SID
            if(Get-LocalUser | Where-Object SID -eq $account.SID){throw 'temporary-account'}
            Note 'removed' $true
        }
    }
}

function Test-HandleTransfer([string]$mode){
    $stageRoot='C:\Program Files\PegasusHandoffFixture'
    $outer=Join-Path $stageRoot 'PegasusCortexInstaller.exe'
    $probe=Join-Path $stageRoot 'fixture.txt'
    if($registered.Count -or $identity.Name.Split('\')[-1] -ne 'WDAGUtilityAccount'){throw 'guest only'}
    $hash=$HandoffSha256
    if(!(Test-Path -LiteralPath $stageRoot)){
        [void][IO.Directory]::CreateDirectory($stageRoot)
        [IO.File]::WriteAllText($probe,'fixture-v1',[Text.Encoding]::ASCII)
        [IO.File]::Copy('C:\Qualification\handoff.exe',$outer,$false)
    }
    Match-File $outer $hash
    function Test-Writable {
        try{$file=[IO.File]::Open($probe,'Open','Write','ReadWrite, Delete');$file.Dispose();return $true}
        catch{if(($_.Exception.GetBaseException().HResult -band 65535) -eq 32){return $false};throw}
    }
    $loss=$mode -eq 'owner-loss'
    if(!(Test-Writable) -or @(Get-Process -Name managed-verifier,inner-installer -ErrorAction SilentlyContinue).Count){throw 'occupied'}
    $si=[Diagnostics.ProcessStartInfo]::new($outer,'--test-'+$mode)
    $si.UseShellExecute=$false
    $si.CreateNoWindow=$true
    $si.WorkingDirectory=$stageRoot
    $si.RedirectStandardError=$true
    $p=[Diagnostics.Process]::Start($si)
    $procId=$p.Id
    $child=$null
    $ready=$false
    $clock=[Diagnostics.Stopwatch]::StartNew()
    try{
        do{
            $dirs=@(Get-ChildItem -LiteralPath 'C:\ProgramData' -Filter "PegasusSetup-$procId-*" -Force -Directory)
            if($dirs.Count -gt 1){throw 'ambiguous'}
            if($dirs.Count -eq 1){
                $stage=$dirs[0].FullName
                $ready=Test-Path -LiteralPath "$stage\guard.ready" -PathType Leaf
                if($ready){break}
            }
            Start-Sleep -Milliseconds 100
        }while((!$p.HasExited -or ($loss -and $p.ExitCode -eq 73 -and $clock.Elapsed.TotalSeconds -lt 5)) -and $clock.Elapsed.TotalSeconds -lt 40)
        if(!$ready){
            if($p.WaitForExit(3000)){
                Note 'outerExit' $p.ExitCode
                $err=if($p.ExitCode -ne 73){$p.StandardError.ReadToEnd()}else{''}
                if($err -match 'Handoff fixture phase [0-9]+, [A-Za-z]+, [A-F0-9]+'){Note 'diagnostic' $Matches[0]}
            }
            throw 'guard'
        }
        $child=@(Get-Process -Name inner-installer -ErrorAction SilentlyContinue|Where-Object {$_.Path -eq "$stage\inner-installer.exe"})
        if($child.Count -ne 1){throw 'identity'}
        $child=$child[0]
        [void]$child.Handle
        if($loss -and (!$p.WaitForExit(6000) -or $p.ExitCode -ne 73)){throw 'owner'}
        if($p.HasExited -ne $loss -or $child.HasExited -or (Test-Writable)){throw 'custody'}
        if((Get-Content -LiteralPath "$stage\guard.ready" -Raw) -cne 'guard-admitted'){throw 'guard marker'}
        Note 'guardAccepted' $true
        Note 'outerExited' ([bool]$p.HasExited)
        Note 'sourceShareDeniedWhileInnerLive' $true
        $f=[IO.File]::Open("$stage\guard.release",'CreateNew','Write','None');$f.Dispose()
        if(!$child.WaitForExit(8000) -or $child.ExitCode -ne 0){throw 'inner'}
        Note 'innerExit' $child.ExitCode
        if(!$p.WaitForExit(10000)){throw 'live'}
        Note 'outerExit' $p.ExitCode
        if(!$loss -and ($p.ExitCode -ne 0 -or (Test-Path -LiteralPath $stage))){throw 'clean'}
        if(!(Test-Writable)){throw 'source remains held'}
        Note 'sourceReleased' $true
        if ((Test-Path -LiteralPath $stage) -ne $loss){throw 'stage disposition'}
        Note 'stageRetained' $loss
    }finally{if($child -is [Diagnostics.Process]){$child.Dispose()};$p.Dispose()}
}

Test-ProtectedLoad
Test-HandleTransfer 'normal'
Test-HandleTransfer 'owner-loss'
