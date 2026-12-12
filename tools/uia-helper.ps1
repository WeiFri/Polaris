# Polaris —— UI 自动化辅助脚本（开发调试用，不属于应用）
# 用法：. .\uia-helper.ps1 后调用 Invoke-SmartPcNav "云端控制" / Invoke-SmartPcButton "连接"
param()

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Get-SmartPcWindow {
    # 进程名跟随 EXE 名（AssemblyName=Polaris），兼容旧版 SmartPCManager
    $proc = Get-Process Polaris, SmartPCManager -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $proc) { return $null }
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    for ($i = 0; $i -lt 40; $i++) {
        $all = $root.FindAll([System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $all) {
            try {
                if ($w.Current.ProcessId -eq $proc.Id -and $w.Current.ControlType.ProgrammaticName -like "*Window*") {
                    return $w
                }
            } catch { }
        }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

function Find-SmartPcElement {
    param([string]$Name, [string]$ControlType = $null)
    $win = Get-SmartPcWindow
    if (-not $win) { throw "未找到应用窗口" }
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $found = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $found -or $found.Count -eq 0) { return $null }
    if ($ControlType) {
        foreach ($f in $found) {
            if ($f.Current.ControlType.ProgrammaticName -like "*$ControlType*") { return $f }
        }
        return $null
    }
    # 多个同名元素时取最靠左的那个（侧边导航项）
    $best = $null; $bestX = [double]::MaxValue
    foreach ($f in $found) {
        try {
            $r = $f.Current.BoundingRectangle
            if ($r.X -lt $bestX) { $bestX = $r.X; $best = $f }
        } catch { }
    }
    return $best
}

function Invoke-SmartPcNav {
    param([string]$Name)
    $el = Find-SmartPcElement -Name $Name
    if (-not $el) { throw "未找到导航项：$Name" }
    $pat = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pat)) {
        $pat.Select()
    } else {
        $inv = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$inv)) { $inv.Invoke() }
        else { throw "导航项不支持选择或调用：$Name" }
    }
    Start-Sleep -Milliseconds 900
    "已切换到：$Name"
}

function Invoke-SmartPcButton {
    param([string]$Name)
    $el = Find-SmartPcElement -Name $Name
    if (-not $el) { throw "未找到按钮：$Name" }
    $inv = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$inv)) {
        $inv.Invoke()
        Start-Sleep -Milliseconds 600
        "已点击：$Name"
    } else {
        throw "元素不可调用：$Name"
    }
}

function Get-SmartPcTexts {
    param([int]$Max = 80)
    $win = Get-SmartPcWindow
    if (-not $win) { throw "未找到应用窗口" }
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $texts = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    $out = @()
    for ($i = 0; $i -lt [Math]::Min($texts.Count, $Max); $i++) {
        try { $n = $texts.Item($i).Current.Name; if ($n) { $out += $n } } catch { }
    }
    return $out
}
