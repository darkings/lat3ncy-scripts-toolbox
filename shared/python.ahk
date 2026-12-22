#Requires AutoHotkey v2.0

; 解析本机 pythonw，换机不用改脚本。
; 顺序：PATH -> 官方 Local\Programs\Python -> Scoop(SCOOP / %USERPROFILE%\scoop) -> 本机历史路径兜底。
class ToolboxPython {
    static ResolvePinned314(exeName := "pythonw.exe") {
        SplitPath A_LineFile, , &sharedDir
        SplitPath sharedDir, , &repoDir
        cfg := repoDir "\tools\raycast-scripts\ocr\.venv314\pyvenv.cfg"
        if FileExist(cfg) {
            try {
                text := FileRead(cfg, "UTF-8")
                if RegExMatch(text, "m)^version(?:_info)?\s*=\s*3\.14(?:\.\d+)?\s*$", &v)
                    && RegExMatch(text, "m)^home\s*=\s*(.+?)\s*$", &h) {
                    candidate := RTrim(Trim(h[1]), "\") "\" exeName
                    if FileExist(candidate)
                        return candidate
                }
            } catch {
            }
        }

        localAppData := EnvGet("LOCALAPPDATA")
        if (localAppData = "")
            localAppData := A_AppData "\..\Local"
        uvRoots := [localAppData "\uv\python"]
        userProfile := EnvGet("USERPROFILE")
        if (userProfile != "")
            uvRoots.Push(userProfile "\scoop\persist\uv\python\versions")
        scoopEnv := EnvGet("SCOOP")
        if (scoopEnv != "")
            uvRoots.Push(RTrim(scoopEnv, "\") "\persist\uv\python\versions")
        for uvRoot in uvRoots {
            loop files uvRoot "\cpython-3.14*", "D" {
                candidate := A_LoopFileFullPath "\" exeName
                if FileExist(candidate)
                    return candidate
            }
        }

        official314 := localAppData "\Programs\Python\Python314\" exeName
        if FileExist(official314)
            return official314
        return ""
    }

    static ResolveW() {
        pinned314 := this.ResolvePinned314("pythonw.exe")
        if (pinned314 != "")
            return pinned314

        for dir in StrSplit(EnvGet("PATH"), ";") {
            candidate := RTrim(dir, "\") "\pythonw.exe"
            if (candidate != "\pythonw.exe" && FileExist(candidate))
                return candidate
        }

        localAppData := EnvGet("LOCALAPPDATA")
        if (localAppData = "")
            localAppData := A_AppData "\..\Local"
        official312 := localAppData "\Programs\Python\Python312\pythonw.exe"
        if FileExist(official312)
            return official312
        ; 官方安装器可能是 Python311 / Python313 / Python314，Win32 FindFirstFile 不支持目录段通配符，须先枚举目录。
        loop files localAppData "\Programs\Python\Python3*", "D" {
            candidate := A_LoopFileFullPath "\pythonw.exe"
            if FileExist(candidate)
                return candidate
        }

        scoopRoots := []
        scoopEnv := EnvGet("SCOOP")
        if (scoopEnv != "")
            scoopRoots.Push(RTrim(scoopEnv, "\"))
        userProfile := EnvGet("USERPROFILE")
        if (userProfile != "")
            scoopRoots.Push(userProfile "\scoop")
        ; 本机历史安装位置，只作最后兜底，不能当唯一路径。
        scoopRoots.Push("D:\Applications\Scoop")

        seen := Map()
        for root in scoopRoots {
            if (root = "" || seen.Has(StrLower(root)))
                continue
            seen[StrLower(root)] := true
            for rel in ["apps\python312\current\pythonw.exe", "apps\python\current\pythonw.exe"] {
                candidate := root "\" rel
                if FileExist(candidate)
                    return candidate
            }
        }
        return "pythonw.exe"
    }
}
