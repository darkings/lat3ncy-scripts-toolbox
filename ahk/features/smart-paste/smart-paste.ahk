#Requires AutoHotkey v2.0
#Include ..\..\..\shared\notify\run-nowindow.ahk

class SmartPasteClipboard {
    Capture() => ClipboardAll()

    Clear() {
        A_Clipboard := ""
    }

    Wait(timeoutSeconds) => ClipWait(timeoutSeconds, true)
    ReadText() => A_Clipboard

    Restore(snapshot) {
        A_Clipboard := snapshot
    }
}

class SmartPaste {
    static VsCodeCopyPathShortcut := ""
    static ZedCopyPathShortcut := ""
    ; 辅助脚本的硬上限。RunWait 默认 INFINITE：PowerShell + 剪贴板取图一旦卡住，
    ; AHK 单线程会永久假死（Ctrl+V 没反应、热键全失效）。
    static HelperTimeoutMs := 15000

    static Configure(vsCodeCopyPathShortcut, zedCopyPathShortcut) {
        this.VsCodeCopyPathShortcut := vsCodeCopyPathShortcut
        this.ZedCopyPathShortcut := zedCopyPathShortcut
    }

    static HelperPath() {
        return A_ScriptDir "\features\smart-paste\save-clipboard-image.ps1"
    }

    static EnsureHelperAvailable(path := unset) {
        if !IsSet(path)
            path := this.HelperPath()
        if !FileExist(path)
            throw Error("智能粘贴辅助脚本不存在：" path)
        return path
    }

    static ChooseAction(hasFiles, hasImage, isExplorer, isCopyPathCapableEditor) {
        if hasFiles || !hasImage
            return "normal-paste"
        if isExplorer
            return "save-explorer-image"
        if isCopyPathCapableEditor
            return "probe-copy-path-image"
        return "normal-paste"
    }

    static HasFiles() {
        return DllCall("User32\IsClipboardFormatAvailable", "UInt", 15, "Int") != 0
    }

    static HasImage() {
        for format in [2, 8, 17] {
            if DllCall("User32\IsClipboardFormatAvailable", "UInt", format, "Int")
                return true
        }

        static pngFormat := DllCall("User32\RegisterClipboardFormatW", "Str", "PNG", "UInt")
        return pngFormat && DllCall("User32\IsClipboardFormatAvailable", "UInt", pngFormat, "Int") != 0
    }

    static GetActiveExplorerPath() {
        activeHwnd := WinExist("A")
        if !activeHwnd
            return ""

        try {
            if (WinGetClass("ahk_id " activeHwnd) != "CabinetWClass")
                return ""

            activeTab := 0
            try activeTab := ControlGetHwnd("ShellTabWindowClass1", activeHwnd)

            fallbackPath := ""
            for window in ComObject("Shell.Application").Windows {
                try {
                    if (Integer(window.HWND) != Integer(activeHwnd))
                        continue
                    path := window.Document.Folder.Self.Path
                    if !InStr(FileExist(path), "D")
                        continue
                    if !activeTab
                        return path
                    if (fallbackPath = "")
                        fallbackPath := path
                    if (this.GetShellWindowTabHwnd(window) = activeTab)
                        return path
                }
            }
            return fallbackPath
        } catch {
            return ""
        }
        return ""
    }

    static GetShellWindowTabHwnd(window) {
        try {
            isp := ComObjQuery(window, "{6D5140C1-7436-11CE-8034-00AA006009FA}") ; IID_IServiceProvider
            if !isp
                return 0
            sid := Buffer(16), iid := Buffer(16)
            DllCall("Ole32\CLSIDFromString", "WStr", "{4C96BE40-915C-11CF-99D3-00AA004AE837}", "Ptr", sid)
            DllCall("Ole32\CLSIDFromString", "WStr", "{000214E2-0000-0000-C000-000000000046}", "Ptr", iid)
            shellBrowser := 0
            hr := ComCall(3, isp, "Ptr", sid, "Ptr", iid, "Ptr*", &shellBrowser)
            if (hr != 0 || !shellBrowser)
                return 0
            tabHwnd := 0
            try {
                ComCall(3, shellBrowser, "Ptr*", &tabHwnd)
            } finally {
                ObjRelease(shellBrowser)
            }
            return Integer(tabHwnd)
        } catch {
            return 0
        }
    }

    static DirectoryFromCopiedPath(value) {
        value := Trim(value)
        if !value || InStr(value, "`r") || InStr(value, "`n")
            return ""

        if (StrLen(value) >= 2) {
            first := SubStr(value, 1, 1)
            last := SubStr(value, -1)
            if ((first = '"' && last = '"') || (first = "'" && last = "'"))
                value := SubStr(value, 2, -1)
        }

        attributes := FileExist(value)
        return InStr(attributes, "D") ? value : ""
    }

    static GetCopyPathSelectedDirectory(copyPathShortcut, clipboard := unset, sendCopyPath := unset) {
        if !IsSet(clipboard)
            clipboard := SmartPasteClipboard()
        if !IsSet(sendCopyPath)
            sendCopyPath := shortcut => this.SendCopyPathKey(shortcut)

        snapshot := clipboard.Capture()
        try {
            clipboard.Clear()
            sendCopyPath.Call(copyPathShortcut)
            if !clipboard.Wait(0.75)
                return ""
            value := clipboard.ReadText()
            return this.DirectoryFromCopiedPath(value)
        } finally {
            clipboard.Restore(snapshot)
        }
    }

    static GetCurrentFileParentDirectory(keys := unset, clipboard := unset, sendSequence := unset) {
        if !IsSet(keys)
            keys := ["^k", "p"]
        if !IsSet(clipboard)
            clipboard := SmartPasteClipboard()
        if !IsSet(sendSequence)
            sendSequence := () => this.SendCopyPathSequence(keys)

        snapshot := clipboard.Capture()
        try {
            clipboard.Clear()
            sendSequence.Call()
            if !clipboard.Wait(0.75)
                return ""
            value := Trim(clipboard.ReadText())
            if !value || InStr(value, "`r") || InStr(value, "`n")
                return ""

            if (StrLen(value) >= 2) {
                first := SubStr(value, 1, 1)
                last := SubStr(value, -1)
                if ((first = '"' && last = '"') || (first = "'" && last = "'"))
                    value := SubStr(value, 2, -1)
            }

            attributes := FileExist(value)
            if !attributes
                return ""
            if InStr(attributes, "D")
                return value
            SplitPath value, , &parent
            return InStr(FileExist(parent), "D") ? parent : ""
        } finally {
            clipboard.Restore(snapshot)
        }
    }

    static SendCopyPathKey(shortcut) {
        Send "{Ctrl up}"
        Send shortcut
    }

    static SendCopyPathSequence(keys) {
        Send "{Ctrl up}"
        for key in keys {
            Send key
            Sleep 30
        }
    }

    static Paste(_hotkeyName := "", receiverProbe := unset) {
        if IsSet(receiverProbe)
            return receiverProbe.Call(this)

        hasFiles := this.HasFiles()
        hasImage := this.HasImage()
        isExplorer := WinActive("ahk_class CabinetWClass") != 0
        isVsCode := WinActive("ahk_exe Code.exe") != 0
        isZed := WinActive("ahk_exe zed.exe") != 0
        action := this.ChooseAction(hasFiles, hasImage, isExplorer, isVsCode || isZed)

        if (action = "normal-paste") {
            Send "^v"
            return
        }

        if (action = "save-explorer-image") {
            explorerPath := this.GetActiveExplorerPath()
            if explorerPath
                this.SaveClipboardImage(explorerPath)
            else
                Notify.Error("!", "当前位置无法保存图片")
            return
        }

        copyPathShortcut := isZed
            ? this.ZedCopyPathShortcut
            : this.VsCodeCopyPathShortcut
        if !copyPathShortcut {
            Notify.Error("×", "智能粘贴尚未配置")
            return
        }
        try {
            destination := this.GetCopyPathSelectedDirectory(copyPathShortcut)
        } catch as probeError {
            destination := ""
        }
        if !destination && !isZed {
            try {
                destination := this.GetCurrentFileParentDirectory()
            } catch as probeError {
                destination := ""
            }
        }

        ; 探测不到目录时按原生粘贴处理，不再向 Zed/终端发送破坏性 {Up} 或 ^k p。
        if destination
            this.SaveClipboardImage(destination)
        else
            Send "^v"
    }

    static SaveClipboardImage(destination) {
        ; 优先使用原生 .NET 10 toolbox-cli.exe（~30ms，零 PowerShell 冷启动）。
        cliExe := A_ScriptDir "\..\out\toolbox-cli.exe"
        if FileExist(cliExe) {
            fileName := "clipboard-" FormatTime(, "yyyyMMdd-HHmmss") "-" SubStr(this.NewGuid(), 1, 6) ".png"
            outPath := RTrim(destination, "\") "\" fileName
            cmd := this.QuoteArgument(cliExe) " clipboard-save-image --out " this.QuoteArgument(outPath)
            try {
                exitCode := ProcessNoWindow.RunWait(cmd, "", this.HelperTimeoutMs)
                if (exitCode = 0 && FileExist(outPath)) {
                    Notify.State("✓", "已保存 " fileName)
                    return true
                }
            } catch {
            }
        }

        helperPath := this.EnsureHelperAvailable()

        processId := DllCall("Kernel32\GetCurrentProcessId", "UInt")
        resultFile := A_Temp "\ahk-clipboard-image-" processId "-" this.NewGuid() ".txt"
        command := "powershell.exe -NoLogo -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -File "
            . this.QuoteArgument(helperPath)
            . " -Destination " this.QuoteArgument(destination)
            . " -ResultFile " this.QuoteArgument(resultFile)

        try {
            exitCode := ProcessNoWindow.RunWait(command, "", this.HelperTimeoutMs)
            if (exitCode != 0 || !FileExist(resultFile)) {
                Notify.Error("×", "图片保存失败")
                return false
            }

            outputPath := Trim(FileRead(resultFile, "UTF-8"))
            SplitPath outputPath, &fileName, , &extension
            if (!outputPath || StrLower(extension) != "png" || !FileExist(outputPath)) {
                Notify.Error("×", "图片保存失败")
                return false
            }

            ; 降级为光标处轻量提示芯片，避免频繁弹系统 Toast
            Notify.State("✓", "已保存 " fileName)
            return true
        } catch {
            Notify.Error("×", "图片保存失败")
            return false
        } finally {
            if FileExist(resultFile)
                try FileDelete resultFile
        }
    }

    static NewGuid() {
        guidBuffer := Buffer(16, 0)
        if DllCall("Ole32\CoCreateGuid", "Ptr", guidBuffer.Ptr, "Int") != 0
            throw Error("无法创建结果文件标识")
        textBuffer := Buffer(78, 0)
        DllCall("Ole32\StringFromGUID2", "Ptr", guidBuffer.Ptr, "Ptr", textBuffer.Ptr, "Int", 39, "Int")
        return Trim(StrGet(textBuffer, "UTF-16"), "{}")
    }

    static QuoteArgument(value) {
        value := RegExReplace(value, '(\\*)"', '$1$1\"')
        value := RegExReplace(value, '(\\+)$', '$1$1')
        return '"' value '"'
    }

}

SmartPaste.HotkeyCallback := ObjBindMethod(SmartPaste, "Paste")
