#Requires AutoHotkey v2.0

; macOS「摇一下指针变大」的 Windows 版。
; 摇动检测与光标缩放全部由常驻、DPI 感知的 C# 辅助进程（cursor-size.exe）完成：
;   - 通过隐藏消息窗口注册 Raw Input（WM_INPUT + RIDEV_INPUTSINK，含鼠标与 Precision Touchpad HID），
;     不会被 Win11 静默卸载，光标贴在屏幕边缘也能收到相对位移；
;   - 运行前将编译产物按原始字节暂存到 %LOCALAPPDATA%\lat3ncy-toolbox\bin\cursor-size.exe，
;     避免仓库目录的 NTFS Low Mandatory Label 导致子进程被降权为 Low Integrity（IL=0x1000）并被 UIPI 拦截 WM_INPUT；
;   - 采用 KDE Plasma 6 KWin 风格的滑动窗折叠比（L/B）+ 重采样累计转角检测，结合 DPI 归一化与
;     触控板双指/滚轮/按键抑制，仅在真正来回晃动或画圈时平滑阶梯放大，还原统一走 SPI_SETCURSORS。
; 本 AHK 模块仅负责随工具箱启停、单实例回收与异常拉起，不再每 16ms 轮询 GetCursorPos。
; cursor-size.ps1 已废弃，不再被调用。
class FindMouse {
    static Enabled := true
    static SizerPort := 47631
    static SizerRecvTimeoutMs := 600
    static ReapWaitMs := 800
    static WatchdogMs := 3000
    static Hook := 0
    static ExitBound := 0
    static StartCallback := 0
    static WatchCallback := 0
    static HelperPid := 0
    static UseNativeHost := false
    static HostedInHud := false
    static WinsockReady := false
    static LastError := 0
    static LastSizerResult := "idle"
    static LastReapResult := "none"
    static MutexName := ""
    static MutexHandle := 0

    static __New() {
        this.StartCallback := ObjBindMethod(this, "Start")
        this.WatchCallback := ObjBindMethod(this, "WatchHelper")
        if !IsSet(IsToolboxTestMode) || !IsToolboxTestMode()
            SetTimer(this.StartCallback, -1500)
    }

    static Start(*) {
        SetTimer(this.StartCallback, 0)
        if IsSet(ToolboxControls) && !ToolboxControls.FeatureEnabled("FindMouse")
            return false
        if !this.Enabled || this.Hook
            return false
        this.Hook := 1
        this.LastError := 0
        if !this.ExitBound {
            this.ExitBound := ObjBindMethod(this, "OnExit")
            OnExit(this.ExitBound)
        }
        ; 上一次被硬杀时可能留下放大态的光标和无主助手，先把它们收干净。
        this.ReapOrphanSizer()
        if this.EnsureSizer()
            this.LastSizerResult := this.SendRaw("ping")
        else
            this.LastSizerResult := "unavailable"
        SetTimer(this.WatchCallback, this.WatchdogMs)
        return true
    }

    static Stop() {
        SetTimer(this.StartCallback, 0)
        SetTimer(this.WatchCallback, 0)
        this.Hook := 0
        if this.HostedInHud {
            this.SendPipe("pause")
            this.HostedInHud := false
        } else {
            this.SendSizer("stop")
        }
        this.ReleaseParentMutex()
    }

    static OnExit(*) {
        this.Stop()
    }

    static WatchHelper(*) {
        if !this.Hook || !this.Enabled
            return
        if IsSet(ToolboxControls) && !ToolboxControls.FeatureEnabled("FindMouse") {
            this.Stop()
            return
        }
        if this.HostedInHud {
            if this.PipeOpen()
                return
            this.HostedInHud := false
        } else {
            if this.IsHostedPipeAlive() {
                this.HostedInHud := true
                this.UseNativeHost := true
                this.HelperPid := 0
                this.SendPipe("resume")
                return
            }
            if (this.HelperPid && ProcessExist(this.HelperPid))
                return
        }
        this.ReapOrphanSizer()
        if this.EnsureSizer()
            this.LastSizerResult := this.SendRaw("ping")
        else
            this.LastSizerResult := "unavailable"
    }

    static IsHostedPipeAlive() {
        if !this.PipeOpen()
            return false
        resp := this.SendPipe("status")
        return InStr(resp, "hosted=1") > 0
    }

    static RepoRoot() {
        SplitPath A_LineFile, , &featuresDir
        SplitPath featuresDir, , &ahkDir
        SplitPath ahkDir, , &repoDir
        return RTrim(repoDir, "\/")
    }

    static HostOutDir() {
        return this.RepoRoot() "\out"
    }

    static HostExe() {
        return this.HostOutDir() "\CursorSizeHost.exe"
    }

    static PipeName() {
        text := StrLower(this.RepoRoot())
        buf := Buffer(StrPut(text, "UTF-8") - 1)
        StrPut(text, buf, "UTF-8")
        hash := 2166136261
        Loop buf.Size
            hash := ((hash ^ NumGet(buf, A_Index - 1, "UChar")) * 16777619) & 0xFFFFFFFF
        return "Lat3ncyFindMouse-" Format("{:08x}", hash)
    }

    static PipePath() {
        return "\\.\pipe\" this.PipeName()
    }

    static SizerDir() {
        return A_ScriptDir "\features\find-mouse"
    }

    static SizerSource() {
        return this.SizerDir() "\cursor-size.cs"
    }

    static SizerExe() {
        return this.SizerDir() "\cursor-size.exe"
    }

    static StagedSizerDir() {
        localAppData := EnvGet("LOCALAPPDATA")
        if (localAppData = "")
            return ""
        return localAppData "\lat3ncy-toolbox\bin"
    }

    static StagedSizerExe() {
        dir := this.StagedSizerDir()
        if (dir = "")
            return this.SizerExe()
        return dir "\cursor-size.exe"
    }

    ; 仓库目录若带 NTFS Low Mandatory Label，直接运行其中的 exe 会被内核降权为 IL=0x1000，
    ; 进而触发 UIPI 静默丢弃所有 WM_INPUT/Precision Touchpad 事件。
    ; 按原始字节重新写入 %LOCALAPPDATA%\lat3ncy-toolbox\bin 可继承正常的 Medium Integrity（IL=0x2000）。
    static StageSizerExe() {
        if !this.EnsureSizerExe()
            return ""
        src := this.SizerExe()
        dst := this.StagedSizerExe()
        if (dst = src)
            return src
        needsCopy := !FileExist(dst)
        if !needsCopy {
            try {
                if (FileGetSize(dst) != FileGetSize(src) || FileGetTime(dst, "M") < FileGetTime(src, "M"))
                    needsCopy := true
            } catch {
                needsCopy := true
            }
        }
        if !needsCopy
            return dst
        dir := this.StagedSizerDir()
        tmp := dst ".tmp." DllCall("GetCurrentProcessId", "UInt") "." A_TickCount
        try {
            DirCreate(dir)
            bytes := FileRead(src, "RAW")
            f := FileOpen(tmp, "w")
            if !f
                throw Error("open staged temp failed")
            f.RawWrite(bytes)
            f.Close()
            try {
                FileMove(tmp, dst, true)
            } catch {
                Sleep 150
                FileMove(tmp, dst, true)
            }
            return dst
        } catch {
            try if FileExist(tmp)
                FileDelete(tmp)
            return FileExist(dst) ? dst : src
        }
    }

    static EnsureSizerExe() {
        source := this.SizerSource()
        exe := this.SizerExe()
        if !FileExist(source)
            return false
        if FileExist(exe) && FileGetTime(exe, "M") >= FileGetTime(source, "M")
            return true
        compiler := A_WinDir "\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
        if !FileExist(compiler)
            compiler := A_WinDir "\Microsoft.NET\Framework\v4.0.30319\csc.exe"
        if !FileExist(compiler)
            return false
        command := Format('"{1}" /nologo /optimize+ /out:"{2}" "{3}"', compiler, exe, source)
        ; 编译卡住不能把脚本线程一起拖死，超时就杀进程树。
        try {
            return ProcessNoWindow.RunWait(command, "", 15000) = 0 && FileExist(exe)
        } catch {
            return false
        }
    }

    static StagedHostDir() {
        dir := this.StagedSizerDir()
        if (dir = "")
            return ""
        return dir "\cursor-size-host"
    }

    static CopyFileRawIfChanged(src, dst) {
        if !FileExist(src)
            return false
        needsCopy := !FileExist(dst)
        if !needsCopy {
            try {
                if (FileGetSize(dst) != FileGetSize(src) || FileGetTime(dst, "M") < FileGetTime(src, "M"))
                    needsCopy := true
            } catch {
                needsCopy := true
            }
        }
        if !needsCopy
            return true
        tmp := dst ".tmp." DllCall("GetCurrentProcessId", "UInt") "." A_TickCount
        try {
            bytes := FileRead(src, "RAW")
            f := FileOpen(tmp, "w")
            if !f
                throw Error("open staged temp failed")
            f.RawWrite(bytes)
            f.Close()
            try {
                FileMove(tmp, dst, true)
            } catch {
                Sleep 150
                FileMove(tmp, dst, true)
            }
            return true
        } catch {
            try if FileExist(tmp)
                FileDelete(tmp)
            return FileExist(dst) ? true : false
        }
    }

    static StageHostBinaries() {
        srcExe := this.HostExe()
        if !FileExist(srcExe)
            return ""
        dstDir := this.StagedHostDir()
        if (dstDir = "")
            return srcExe
        try DirCreate(dstDir)
        catch
            return srcExe
        outDir := this.HostOutDir()
        files := [
            "CursorSizeHost.exe",
            "CursorSizeHost.dll",
            "CursorSizeHost.deps.json",
            "CursorSizeHost.runtimeconfig.json",
            "Toolbox.Core.dll",
            "Microsoft.Windows.SDK.NET.dll",
            "WinRT.Runtime.dll"
        ]
        for name in files {
            src := outDir "\" name
            if FileExist(src)
                this.CopyFileRawIfChanged(src, dstDir "\" name)
        }
        dstExe := dstDir "\CursorSizeHost.exe"
        return FileExist(dstExe) ? dstExe : srcExe
    }

    static EnsureSizer() {
        if this.HostedInHud && this.PipeOpen()
            return true
        if (this.HelperPid && ProcessExist(this.HelperPid))
            return true
        ; 优先复用 ImeHudWinUi 内置的 FindMouse 宿主管道（零额外 CLR 进程）
        if this.IsHostedPipeAlive() {
            this.HostedInHud := true
            this.UseNativeHost := true
            this.HelperPid := 0
            this.SendPipe("resume")
            return true
        }
        if ProcessExist("ImeHudWinUi.exe") {
            deadline := A_TickCount + 1200
            while (A_TickCount < deadline) {
                if this.IsHostedPipeAlive() {
                    this.HostedInHud := true
                    this.UseNativeHost := true
                    this.HelperPid := 0
                    this.SendPipe("resume")
                    return true
                }
                Sleep 50
            }
        }
        this.HostedInHud := false
        if FileExist(this.HostExe()) {
            exe := this.StageHostBinaries()
            if (exe != "" && FileExist(exe)) {
                this.UseNativeHost := true
                try {
                    this.EnsureParentMutex()
                    cmd := Format(
                        '"{1}" --repo "{2}" --owner-pid {3} --owner-mutex "{4}" --pipe "{5}"',
                        exe,
                        this.RepoRoot(),
                        DllCall("GetCurrentProcessId", "UInt"),
                        this.MutexName,
                        this.PipeName()
                    )
                    this.HelperPid := ProcessNoWindow.Run(cmd)
                } catch {
                    this.HelperPid := 0
                    this.UseNativeHost := false
                }
                if this.UseNativeHost {
                    deadline := A_TickCount + 2500
                    while (A_TickCount < deadline) {
                        if this.PipeOpen()
                            return true
                        Sleep 25
                    }
                    if this.PipeOpen()
                        return true
                    ; 若新宿主未能就绪，尝试清理并回退旧助手
                    this.SendPipe("stop")
                    this.HelperPid := 0
                    this.UseNativeHost := false
                }
            }
        }
        this.UseNativeHost := false
        exe := this.StageSizerExe()
        if (exe = "" || !FileExist(exe))
            return false
        try {
            ; PID 只作诊断；存活判定交给命名互斥体——脚本被强杀时它变成 abandoned，
            ; 助手能确定地发现自己成了孤儿并还原光标。查 PID 会被权限差异静默挡住。
            this.EnsureParentMutex()
            this.HelperPid := ProcessNoWindow.Run(Format('"{1}" serve {2} "{3}"', exe, DllCall("GetCurrentProcessId", "UInt"), this.MutexName))
        } catch {
            this.HelperPid := 0
            return false
        }
        deadline := A_TickCount + 2000
        while (A_TickCount < deadline) {
            if this.PortOpen()
                return true
            Sleep 20
        }
        return this.PortOpen()
    }

    ; 自己持有父进程信号。bInitialOwner=TRUE：句柄随进程一起消失，互斥体即被放弃。
    static EnsureParentMutex() {
        if this.MutexHandle
            return true
        this.MutexName := "DSH-CursorSizer-" DllCall("GetCurrentProcessId", "UInt") "-" A_TickCount
        this.MutexHandle := DllCall("CreateMutexW", "Ptr", 0, "Int", 1, "WStr", this.MutexName, "Ptr")
        if !this.MutexHandle {
            this.MutexName := ""
            return false
        }
        return true
    }

    ; 正常停机时主动放掉信号，让助手马上收尾；强杀时不做任何事，句柄自动消失。
    static ReleaseParentMutex() {
        if this.MutexHandle {
            DllCall("ReleaseMutex", "Ptr", this.MutexHandle)
            DllCall("CloseHandle", "Ptr", this.MutexHandle)
        }
        this.MutexHandle := 0
        this.MutexName := ""
    }

    ; 上一个 AHK 被硬杀时，助手可能还活着并绑着端口：它不认识新脚本，父进程守护
    ; 也指向已经死掉的进程。先让它把光标还原、退出，之后启动的才是本次脚本的子进程。
    static ReapOrphanSizer() {
        if (this.HelperPid && ProcessExist(this.HelperPid))
            return false
        if this.IsHostedPipeAlive()
            return false
        reaped := false
        if this.PipeOpen() {
            this.SendPipe("rest")
            this.SendPipe("stop")
            deadline := A_TickCount + this.ReapWaitMs
            while (A_TickCount < deadline) {
                if !this.PipeOpen() {
                    this.LastReapResult := "reaped"
                    reaped := true
                    break
                }
                Sleep 25
            }
            if !reaped
                this.LastReapResult := "stale"
        }
        if this.EnsureWinsock() && this.PortOpen() {
            this.SendTcpRaw("rest")
            this.SendTcpRaw("stop")
            deadline := A_TickCount + this.ReapWaitMs
            legacyReaped := false
            while (A_TickCount < deadline) {
                if !this.PortOpen() {
                    this.LastReapResult := "reaped"
                    legacyReaped := true
                    reaped := true
                    break
                }
                Sleep 25
            }
            if !legacyReaped
                this.LastReapResult := "stale"
        }
        return reaped
    }

    static PipeOpen() {
        return DllCall("kernel32\WaitNamedPipeW", "WStr", this.PipePath(), "UInt", 50, "Int") != 0
    }

    static SendPipe(command) {
        pipePath := this.PipePath()
        hPipe := DllCall(
            "kernel32\CreateFileW",
            "WStr", pipePath,
            "UInt", 0xC0000000, ; GENERIC_READ | GENERIC_WRITE
            "UInt", 0,
            "Ptr", 0,
            "UInt", 3, ; OPEN_EXISTING
            "UInt", 0,
            "Ptr", 0,
            "Ptr"
        )
        if (hPipe = -1) {
            err := A_LastError
            if (err = 231) { ; ERROR_PIPE_BUSY
                if !DllCall("kernel32\WaitNamedPipeW", "WStr", pipePath, "UInt", this.SizerRecvTimeoutMs, "Int") {
                    this.LastError := A_LastError
                    return "timeout"
                }
                hPipe := DllCall("kernel32\CreateFileW", "WStr", pipePath, "UInt", 0xC0000000, "UInt", 0, "Ptr", 0, "UInt", 3, "UInt", 0, "Ptr", 0, "Ptr")
            }
            if (hPipe = -1) {
                this.LastError := A_LastError
                return "connect"
            }
        }
        try {
            payload := Buffer(StrPut(command "`n", "UTF-8") - 1)
            StrPut(command "`n", payload, "UTF-8")
            written := 0
            if !DllCall("kernel32\WriteFile", "Ptr", hPipe, "Ptr", payload, "UInt", payload.Size, "UInt*", &written, "Ptr", 0, "Int") || written <= 0
                return "fail"
            reply := Buffer(512, 0)
            read := 0
            if !DllCall("kernel32\ReadFile", "Ptr", hPipe, "Ptr", reply, "UInt", reply.Size - 1, "UInt*", &read, "Ptr", 0, "Int") || read <= 0 {
                this.LastError := A_LastError
                return "empty"
            }
            text := Trim(StrGet(reply, read, "UTF-8"), " `t`r`n")
            return text = "" ? "empty" : text
        } finally {
            DllCall("kernel32\CloseHandle", "Ptr", hPipe)
        }
    }

    static EnsureWinsock() {
        if this.WinsockReady
            return true
        data := Buffer(408, 0)
        if DllCall("ws2_32\WSAStartup", "UShort", 0x0202, "Ptr", data, "Int")
            return false
        this.WinsockReady := true
        return true
    }

    static PortOpen() {
        if !this.EnsureWinsock()
            return false
        socket := DllCall("ws2_32\socket", "Int", 2, "Int", 1, "Int", 6, "Ptr")
        if (socket = -1)
            return false
        addr := Buffer(16, 0)
        NumPut("UShort", 2, addr, 0)
        NumPut("UShort", DllCall("ws2_32\htons", "UShort", this.SizerPort, "UShort"), addr, 2)
        NumPut("UInt", 0x0100007F, addr, 4)
        ok := DllCall("ws2_32\connect", "Ptr", socket, "Ptr", addr, "Int", 16, "Int") = 0
        DllCall("ws2_32\closesocket", "Ptr", socket)
        return ok
    }

    ; recv 没有超时的话，助手一挂（或半开连接）就永久阻塞脚本线程。
    static ApplySocketTimeout(socket) {
        timeout := Buffer(4, 0)
        NumPut("Int", this.SizerRecvTimeoutMs, timeout, 0)
        DllCall("ws2_32\setsockopt", "Ptr", socket, "Int", 0xFFFF, "Int", 0x1006, "Ptr", timeout, "Int", 4)
        DllCall("ws2_32\setsockopt", "Ptr", socket, "Int", 0xFFFF, "Int", 0x1005, "Ptr", timeout, "Int", 4)
    }

    static SendSizer(command) {
        if (command != "stop" && !this.EnsureSizer())
            return "unavailable"
        if this.UseNativeHost {
            result := this.SendPipe(command)
            if (command = "stop")
                this.HelperPid := 0
            return result
        }
        if !this.EnsureWinsock()
            return "winsock"
        result := this.SendTcpRaw(command)
        if (command = "stop")
            this.HelperPid := 0
        return result
    }

    static SendRaw(command) {
        if this.UseNativeHost
            return this.SendPipe(command)
        return this.SendTcpRaw(command)
    }

    static SendTcpRaw(command) {
        socket := DllCall("ws2_32\socket", "Int", 2, "Int", 1, "Int", 6, "Ptr")
        if (socket = -1)
            return "socket"
        this.ApplySocketTimeout(socket)
        addr := Buffer(16, 0)
        NumPut("UShort", 2, addr, 0)
        NumPut("UShort", DllCall("ws2_32\htons", "UShort", this.SizerPort, "UShort"), addr, 2)
        NumPut("UInt", 0x0100007F, addr, 4)
        if DllCall("ws2_32\connect", "Ptr", socket, "Ptr", addr, "Int", 16, "Int") {
            this.LastError := DllCall("ws2_32\WSAGetLastError", "Int")
            DllCall("ws2_32\closesocket", "Ptr", socket)
            return "connect"
        }
        payload := Buffer(StrPut(command "`n", "UTF-8") - 1)
        StrPut(command "`n", payload, "UTF-8")
        if (DllCall("ws2_32\send", "Ptr", socket, "Ptr", payload, "Int", payload.Size, "Int", 0, "Int") <= 0) {
            DllCall("ws2_32\closesocket", "Ptr", socket)
            return "fail"
        }
        reply := Buffer(512, 0)
        read := DllCall("ws2_32\recv", "Ptr", socket, "Ptr", reply, "Int", reply.Size - 1, "Int", 0, "Int")
        err := (read <= 0) ? DllCall("ws2_32\WSAGetLastError", "Int") : 0
        DllCall("ws2_32\closesocket", "Ptr", socket)
        if (read <= 0) {
            ; 10060 WSAETIMEDOUT：助手收下了请求但没在期限内回话。
            if (err = 10060) {
                this.LastError := err
                return "timeout"
            }
            return "empty"
        }
        text := Trim(StrGet(reply, read, "UTF-8"), " `t`r`n")
        return text = "" ? "empty" : text
    }
}
