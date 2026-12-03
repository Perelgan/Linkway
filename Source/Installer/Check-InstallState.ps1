$ErrorActionPreference = 'Stop'
try {
    $directory = $env:LINKWAY_SETUP_DIRECTORY
    if ($directory -notmatch '^[a-zA-Z]:\\.+' -or $directory -match '[*?]') { exit 13 }
    $directory = [IO.Path]::GetFullPath($directory).TrimEnd('\')
    if ($directory.Length -lt 4) { exit 13 }
    $registered = $env:LINKWAY_SETUP_REGISTERED
    $uninstall = $env:LINKWAY_SETUP_UNINSTALL -eq '1'
    $machine = $env:LINKWAY_SETUP_SCOPE -eq 'AllUsers'
    if ($registered -and $directory -ine $registered.TrimEnd('\')) { exit 13 }
    if (!$uninstall -and !$registered -and (Test-Path -LiteralPath $directory) -and
        @(Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 1).Count) { exit 13 }

    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $trusted = @($sid, 'S-1-5-18', 'S-1-5-32-544', 'S-1-3-0', 'S-1-3-1',
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $firstExisting = $true
    for ($path = $directory; $path; $path = [IO.Path]::GetDirectoryName($path)) {
        if (!(Test-Path -LiteralPath $path)) { continue }
        $item = Get-Item -LiteralPath $path -Force
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { exit 13 }
        if ($machine) {
            $acl = Get-Acl -LiteralPath $path
            if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) { exit 14 }
            $unsafe = [Security.AccessControl.FileSystemRights]'Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
            if ($firstExisting) {
                $unsafe = $unsafe -bor [Security.AccessControl.FileSystemRights]'WriteData, AppendData'
            }
            $access = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
            foreach ($rule in $access) {
                if ($rule.AccessControlType -eq 'Allow' -and ($rule.FileSystemRights -band $unsafe) -and
                    $rule.IdentityReference.Value -notin $trusted -and
                    ($firstExisting -or !($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly))) {
                    exit 14
                }
            }
        }
        $firstExisting = $false
    }

    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if ($machine) {
        $active = Get-Process -Name 'Linkway.Session', 'Linkway.UpdateGuard', 'Linkway.App', 'VPNDesktop.App' -ErrorAction SilentlyContinue |
            Where-Object { $_.ProcessName -in @('Linkway.Session', 'Linkway.UpdateGuard') -or $_.Path -ieq (Join-Path $directory 'Libraries\Linkway.App.exe') -or $_.Path -ieq (Join-Path $directory 'Libraries\VPNDesktop.App.exe') }
        if ($active) { exit 10 }
    }
    foreach ($name in @("Local\VPNDesktop-$sid", "Local\Linkway.Session.v1.$sid.$session", "Local\Linkway.UpdateGuard.v1.$sid.$session")) {
        try {
            $mutex = [Threading.Mutex]::OpenExisting($name)
            $mutex.Dispose()
            exit 10
        } catch [Threading.WaitHandleCannotBeOpenedException] {
        } catch [UnauthorizedAccessException] {
            exit 10
        }
    }

    if ($uninstall) {
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        try {
            $task = $scheduler.GetFolder('\').GetTask("Linkway VPN at sign-in ($sid)")
        } catch {
            if ($_.Exception.HResult -notin -2147024894, -2147024893) { throw }
        }
        if ($task) {
            $xml = [xml] $task.Xml
            if ($xml.Task.Actions.Exec.Command -ieq $env:LINKWAY_SETUP_LAUNCHER -or
                $xml.Task.Actions.Exec.Command -ieq (Join-Path $directory 'VPNDesktop.exe')) { exit 11 }
        }
    }
    exit 0
} catch {
    exit 12
}
