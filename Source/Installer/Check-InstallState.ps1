$ErrorActionPreference = 'Stop'
try {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    foreach ($name in @("Local\VPNDesktop-$sid", "Local\Linkway.Session.v1.$sid.$session")) {
        try {
            $mutex = [Threading.Mutex]::OpenExisting($name)
            $mutex.Dispose()
            exit 10
        } catch [Threading.WaitHandleCannotBeOpenedException] {
        } catch [UnauthorizedAccessException] {
            exit 10
        }
    }

    if ($env:LINKWAY_SETUP_UNINSTALL -eq '1') {
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        try {
            $task = $scheduler.GetFolder('\').GetTask("Linkway VPN at sign-in ($sid)")
        } catch {
            if ($_.Exception.HResult -notin -2147024894, -2147024893) { throw }
        }
        if ($task) {
            $xml = [xml] $task.Xml
            if ($xml.Task.Actions.Exec.Command -ieq $env:LINKWAY_SETUP_LAUNCHER) { exit 11 }
        }
    }
    exit 0
} catch {
    exit 12
}
