#Requires AutoHotkey v2.0
#Include paths.ahk
#Include run-nowindow.ahk

; 项目统一通知 API。state 走芯片 HUD；其余走系统 Toast，失败回退 ToolTip。
class Notify {
    static Mode := "full"
    static ToolTipHideCallback := 0
    static PriorityMap := Map("state", 1, "popup", 2, "info", 2, "success", 3, "error", 4)
    static CurrentLevel := 0
    static ActiveUntil := 0
    static ToastDebounceMs := 250
    static ToastFlushCallback := 0
    static PendingToast := 0
    ; HUD / ToolTip 硬上限：禁止 duration=0 或超大值把窗口钉在桌面上。
    static MaxDurationMs := 10000
    static DefaultDurationMs := 650

    static ClampDuration(duration, fallback := 0) {
        if (fallback <= 0)
            fallback := this.DefaultDurationMs
        try duration := Integer(duration)
        catch
            return fallback
        if (duration <= 0)
            return fallback
        return Min(this.MaxDurationMs, duration)
    }

    static State(icon, text := "", duration := 550) {
        return this.Show("state", icon, text, duration)
    }

    static Success(icon, text := "", duration := 900) {
        return this.Show("success", icon, text, duration)
    }

    static Info(icon, text := "", duration := 750) {
        return this.Show("info", icon, text, duration)
    }

    static Error(icon, text := "", duration := 1400) {
        return this.Show("error", icon, text, duration)
    }

    static Popup(text := "", duration := 0) {
        ; 长文按字数估算显示时间，但绝不超过硬上限，0/负数不能变成“一直挂着”。
        fallback := Min(this.MaxDurationMs, 2500 + 80 * StrLen(text))
        duration := this.ClampDuration(duration, fallback)
        ; 翻译气泡不带 ↔。超高截断时 renderer 打标，这里把原文放进剪贴板。
        ok := this.Show("popup", "", text, duration)
        if NotifyRenderer.LastPopupTruncated {
            try A_Clipboard := text
        }
        return ok
    }

    static Show(type, icon, text := "", duration := 650) {
        if !this.ShouldShow(type)
            return false

        duration := this.ClampDuration(duration)
        level := this.PriorityMap.Has(type) ? this.PriorityMap[type] : 1
        now := A_TickCount
        ; 高优先级保护只压「结果类」通知：错误 Toast 还挂在右下角时，别再叠一条成功/提示。
        ; state / popup 是光标处的芯片，和 Toast 不在同一位置；压掉它等于 CapsLock
        ; 切中英、音频切换这类操作完全没有反馈（而且它本来也不会和 Toast 打架）。
        if (type != "state" && now < this.ActiveUntil && this.CurrentLevel >= 4 && level < 3)
            return false

        ; state 走光标芯片；popup 走光标长气泡；其余结果走系统右下角 Toast
        if (type == "state" || type == "popup") {
            try {
                this.HideToolTip()
                NotifyRenderer.Show(type, icon, text, duration)
                this.CurrentLevel := level
                this.ActiveUntil := now + duration
                return true
            } catch {
                this.ShowToolTip(icon, text, duration)
                return false
            }
        }

        this.CurrentLevel := level
        this.ActiveUntil := now + duration

        ; 连按只保留最后一条结果通知，避免 Toast 一条条排队弹出。
        this.PendingToast := {type: type, icon: icon, text: text, duration: duration}
        SetTimer this.ToastFlushCallback, 0
        SetTimer this.ToastFlushCallback, -Max(1, this.ToastDebounceMs)
        return true
    }

    static FlushToast(*) {
        pending := this.PendingToast
        this.PendingToast := 0
        if !IsObject(pending)
            return false

        if (pending.type == "error") {
            try DllCall("User32\MessageBeep", "UInt", 0x00000010)
        } else if (pending.type == "success") {
            try DllCall("User32\MessageBeep", "UInt", 0x00000040)
        }

        return this.ShowToast(pending.type, pending.icon, pending.text, pending.duration)
    }

    static ShowToast(type, icon, text, duration := 650) {
        title := icon " " ((type == "error") ? "错误" : ((type == "success") ? "成功" : "提示"))
        msg := text
        toastScript := NotifyPaths.ToastScript()
        if (toastScript = "") {
            this.ShowToolTip(icon, text, duration)
            return false
        }

        try {
            cleanM := StrReplace(StrReplace(msg, "`r", ""), "`n", " ")
            cliExe := A_ScriptDir "\..\out\toolbox-cli.exe"
            if FileExist(cliExe) {
                cmd := this.QuoteArg(cliExe) " toast --title " this.QuoteArg(title) " --message " this.QuoteArg(cleanM)
                ProcessNoWindow.Run(cmd)
                return true
            }
            psExe := A_WinDir "\System32\WindowsPowerShell\v1.0\powershell.exe"
            cmd := this.QuoteArg(psExe) " -ExecutionPolicy Bypass -NoProfile -File "
                . this.QuoteArg(toastScript) " " this.QuoteArg(title) " " this.QuoteArg(cleanM)
            ProcessNoWindow.Run(cmd)
            return true
        } catch {
            this.ShowToolTip(icon, text, duration)
            return false
        }
    }

    static QuoteArg(value) {
        text := "" value
        text := RegExReplace(text, '(\\*)"', '$1$1\"')
        text := RegExReplace(text, '(\\+)$', '$1$1')
        return '"' text '"'
    }

    static ShouldShow(type) {
        switch this.Mode {
            case "off":
                return false
            case "errors":
                return type = "error"
            default:
                return true
        }
    }

    static ShowToolTip(icon, text, duration) {
        message := icon
        if (text != "")
            message .= "  " text

        ToolTip message
        SetTimer this.ToolTipHideCallback, 0
        SetTimer this.ToolTipHideCallback, -Max(1, duration)
    }

    static HideToolTip(*) {
        if this.ToolTipHideCallback
            SetTimer this.ToolTipHideCallback, 0
        ToolTip
        ; 不再清零 CurrentLevel / ActiveUntil：它们表示「最近一次通知的优先级」，
        ; 由 ActiveUntil 自己过期。在这里清零会让错误 Toast 的保护被任意一次
        ; ToolTip / 芯片调用提前打断。
    }
}

Notify.ToolTipHideCallback := ObjBindMethod(Notify, "HideToolTip")
Notify.ToastFlushCallback := ObjBindMethod(Notify, "FlushToast")
