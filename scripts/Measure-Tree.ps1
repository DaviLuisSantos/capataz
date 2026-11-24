param(
    [Parameter(Mandatory)][int]$TargetPid,
    [int]$Seconds = 30
)
# Samples every 500 ms the summed WorkingSet of a process tree and prints the peak in MB.
# Usage: .\Measure-Tree.ps1 -TargetPid 1234 -Seconds 60   (alias: -Pid is reserved by PowerShell, use -TargetPid)

function Get-TreePids([int]$root) {
    $all = Get-CimInstance Win32_Process | Select-Object ProcessId, ParentProcessId
    $set = [System.Collections.Generic.HashSet[int]]::new()
    [void]$set.Add($root)
    $queue = [System.Collections.Generic.Queue[int]]::new()
    $queue.Enqueue($root)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        foreach ($p in $all) {
            if ($p.ParentProcessId -eq $cur -and $set.Add([int]$p.ProcessId)) { $queue.Enqueue([int]$p.ProcessId) }
        }
    }
    $set
}

$peak = 0L
$end = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $end) {
    $total = 0L
    foreach ($id in (Get-TreePids $TargetPid)) {
        $proc = Get-Process -Id $id -ErrorAction SilentlyContinue
        if ($proc) { $total += $proc.WorkingSet64 }
    }
    if ($total -gt $peak) { $peak = $total }
    Start-Sleep -Milliseconds 500
}
"{0:N1} MB peak (tree of PID {1}, {2}s)" -f ($peak / 1MB), $TargetPid, $Seconds
