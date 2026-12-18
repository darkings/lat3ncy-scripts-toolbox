# File completion helpers; dot-sourcing never captures or touches the clipboard.
function Get-ToolboxKnownFolderPath
{
  param(
    [Parameter(Mandatory = $true)]
    [string] $FolderId,

    [Parameter(Mandatory = $true)]
    [string] $FallbackPath
  )

  # 直接读 User Shell Folders 注册表，避免每次启动 watcher 都 Add-Type 现场调 csc.exe 编译（省去 400–1200ms）。
  try
  {
    $guidKey = '{' + $FolderId.Trim('{}').ToUpperInvariant() + '}'
    $raw = [Microsoft.Win32.Registry]::GetValue(
      'HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders',
      $guidKey,
      $null
    )
    if ($raw -is [string] -and $raw.Trim())
    {
      $resolved = [Environment]::ExpandEnvironmentVariables($raw.Trim())
      if ($resolved)
      {
        return $resolved
      }
    }
  } catch {}

  return $FallbackPath
}

function Copy-CaptureFileToClipboard
{
  param(
    [Parameter(Mandatory = $true)]
    [string] $Path,

    [Parameter(Mandatory = $true)]
    [ValidateSet('Screenshot', 'Record')]
    [string] $Mode
  )

  if ($Mode -eq 'Record')
  {
    # 视频不能当图片粘贴；按文件放入剪贴板，资源管理器/聊天窗口可直接粘贴该文件。
    Set-Clipboard -LiteralPath $Path
    return
  }

  Add-Type -AssemblyName System.Windows.Forms
  Add-Type -AssemblyName System.Drawing

  # 先读进内存，避免 Image.FromFile 长时间锁住刚保存的 png。
  $bytes = [IO.File]::ReadAllBytes($Path)
  $sourceStream = [IO.MemoryStream]::new($bytes)
  $image = $null
  $pngStream = $null
  try
  {
    $image = [Drawing.Image]::FromStream($sourceStream)
    if ([IO.Path]::GetExtension($Path).Equals('.png', [StringComparison]::OrdinalIgnoreCase))
    {
      # 源文件已是 PNG，直接复用原始字节，避免解码后再重新压缩编码成 PNG。
      $pngStream = [IO.MemoryStream]::new($bytes)
    } else
    {
      $pngStream = [IO.MemoryStream]::new()
      $image.Save($pngStream, [Drawing.Imaging.ImageFormat]::Png)
      $pngStream.Position = 0
    }

    # CF_BITMAP 兼容 Word/QQ；PNG 格式保留透明通道，给支持它的应用用。
    $data = New-Object Windows.Forms.DataObject
    $data.SetImage($image)
    $data.SetData('PNG', $false, $pngStream)
    [Windows.Forms.Clipboard]::SetDataObject($data, $true)
    # copy=true 仍是异步 OLE 拷贝；短暂留窗让 OLE 完成复制。
    Start-Sleep -Milliseconds 50
  }
  finally
  {
    if ($image)
    {
      $image.Dispose()
    }
    if ($pngStream)
    {
      $pngStream.Dispose()
    }
    $sourceStream.Dispose()
  }
}

function Find-ToolboxCaptureFile {
    param([string]$Directory,[string[]]$Extensions,[DateTime]$Since)
    # A cancellation cannot reselect a recent pre-existing capture.
    if(-not [IO.Directory]::Exists($Directory)){return $null}
    $creationFloor=$Since.AddMilliseconds(-250)
    $best=$null;$bestWrite=[DateTime]::MinValue
    try{
        foreach($item in [IO.DirectoryInfo]::new($Directory).EnumerateFiles()){
            $ext=$item.Extension.ToLowerInvariant()
            if($Extensions -notcontains $ext){continue}
            if($item.LastWriteTimeUtc -lt $Since -or $item.CreationTimeUtc -lt $creationFloor){continue}
            if($null -eq $best -or $item.LastWriteTimeUtc -gt $bestWrite){$best=$item;$bestWrite=$item.LastWriteTimeUtc}
        }
    }catch{return $null}
    return $best
}
function Wait-ToolboxCaptureFile {
    param([string]$Directory,[string[]]$Extensions,[DateTime]$Since,[DateTime]$Deadline,[scriptblock]$IsCurrent)
    while(-not (Test-Path -LiteralPath $Directory -PathType Container)){
        if([DateTime]::UtcNow -ge $Deadline -or -not (& $IsCurrent)){return $null}
        Start-Sleep -Milliseconds 150
    }
    $watcher=$null
    try{
        $watcher=[IO.FileSystemWatcher]::new($Directory);$watcher.Filter='*.*';$watcher.IncludeSubdirectories=$false
        $watcher.NotifyFilter=[IO.NotifyFilters]::FileName -bor [IO.NotifyFilters]::LastWrite
        $changeTypes=[IO.WatcherChangeTypes]::Created -bor [IO.WatcherChangeTypes]::Renamed
        while([DateTime]::UtcNow -lt $Deadline){
            if(-not (& $IsCurrent)){return $null}
            $file=Find-ToolboxCaptureFile $Directory $Extensions $Since
            if($file){return $file}
            $remainingMs=[int][Math]::Min(250, [Math]::Max(20, ($Deadline - [DateTime]::UtcNow).TotalMilliseconds))
            # WaitForChanged 同时即时响应 Created 与 Renamed，避免 Renamed 傻等 1s Created 超时，也无事件订阅泄漏。
            [void]$watcher.WaitForChanged($changeTypes, $remainingMs)
        }
    }finally{
        if($watcher){$watcher.Dispose()}
    }
    return $null
}
function Wait-ToolboxCaptureStable {
    param([string]$Path,[DateTime]$Deadline,[scriptblock]$IsCurrent,[int]$PollMilliseconds=500,[int]$RequiredUnchanged=3)
    $previousLength=-1;$previousWrite=[DateTime]::MinValue;$unchanged=0
    while([DateTime]::UtcNow -lt $Deadline){
        if(-not (& $IsCurrent)){return $false}
        try{
            $file=Get-Item -LiteralPath $Path -ErrorAction Stop
            # A recording can pause without being finished; require writer release.
            $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
            try{$length=$stream.Length}finally{$stream.Dispose()}
            if($length -gt 0 -and $length -eq $previousLength -and $file.LastWriteTimeUtc -eq $previousWrite){$unchanged++}else{$unchanged=0}
            $previousLength=$length;$previousWrite=$file.LastWriteTimeUtc
            if($unchanged -ge $RequiredUnchanged){return $true}
        }catch{$unchanged=0}
        Start-Sleep -Milliseconds $PollMilliseconds
    }
    return $false
}
function Copy-ToolboxCaptureExtra {
    param([string]$Source,[string]$Directory,[string]$Repo,[scriptblock]$IsCurrent,[string]$Mode='Screenshot',[string]$NameTemplate='')
    if(-not $Directory -or -not (& $IsCurrent)){return $null}
    $directoryPath=[Environment]::ExpandEnvironmentVariables($Directory)
    if(-not [IO.Path]::IsPathRooted($directoryPath)){$directoryPath=Join-Path $Repo $directoryPath}
    $directoryPath=[IO.Path]::GetFullPath($directoryPath)
    if([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Source)).TrimEnd('\') -ieq $directoryPath.TrimEnd('\')){return $Source}
    [void][IO.Directory]::CreateDirectory($directoryPath)
    $extension=[IO.Path]::GetExtension($Source)
    $template=if($NameTemplate){$NameTemplate}else{'{mode}-{yyyyMMdd}-{HHmmss}-{guid8}'}
    $stamp=[DateTime]::UtcNow;$guid=[guid]::NewGuid().ToString('N')
    $name=$template.Replace('{mode}',$Mode.ToLowerInvariant()).Replace('{yyyyMMdd}',$stamp.ToString('yyyyMMdd')).Replace('{HHmmss}',$stamp.ToString('HHmmss')).Replace('{guid8}',$guid.Substring(0,8)).Replace('{guid}',$guid)
    if($name -match '[\\/:*?"<>|]' -or $name.Contains('..') -or $name.Length -gt 128){throw 'capture-name-template'}
    $destination=Join-Path $directoryPath ($name+$extension)
    if([IO.File]::Exists($destination)){$destination=Join-Path $directoryPath ($name+'-'+$guid.Substring(0,6)+$extension)}
    $temporary=$destination+'.tmp';$inputStream=$null;$outputStream=$null
    try{
        $inputStream=[IO.File]::Open($Source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $outputStream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        $inputStream.CopyTo($outputStream);$outputStream.Flush($true);$outputStream.Dispose();$outputStream=$null
        $inputStream.Dispose();$inputStream=$null
        return (Invoke-ToolboxCaptureCommit $Repo {
            if(-not (& $IsCurrent)){return $null}
            [IO.File]::Move($temporary,$destination)
            return $destination
        })
    }finally{
        if($outputStream){$outputStream.Dispose()};if($inputStream){$inputStream.Dispose()}
        if([IO.File]::Exists($temporary)){[IO.File]::Delete($temporary)}
    }
}
function Complete-ToolboxCapture {
    param([string]$Path,$Options,[string]$Repo,[string]$Mode,[scriptblock]$IsCurrent)
    $result=@{state='stopped';clipboard='not_attempted';extra_copy='not_attempted';extra_path=''}
    if(-not $Options.CopyToClipboard){$result.clipboard='off'}
    if(-not $Options.ExtraDirectory){$result.extra_copy='off'}
    if(-not (& $IsCurrent)){return $result}
    # Copy and clipboard are independent: a bad optional directory cannot prevent paste.
    if($Options.ExtraDirectory){
        try{$copied=Copy-ToolboxCaptureExtra $Path $Options.ExtraDirectory $Repo $IsCurrent -Mode $Mode -NameTemplate $Options.NameTemplate;if($copied){$result.extra_copy='success';$result.extra_path=$copied}else{$result.extra_copy='failed'}}catch{$result.extra_copy='failed'}
    }
    if($Options.CopyToClipboard){try{Invoke-ToolboxCaptureCommit $Repo {
        if(& $IsCurrent){Copy-CaptureFileToClipboard -Path $Path -Mode $Mode;$result.clipboard='success'}
    }}catch{$result.clipboard='failed'}}
    $outcomes=@($result.clipboard,$result.extra_copy)
    if($outcomes -contains 'failed'){$result.state=if($outcomes -contains 'success'){'partial'}else{'failed'}}
    elseif($outcomes -notcontains 'not_attempted'){$result.state='completed'}
    return $result
}

function Invoke-ToolboxCaptureAfterAction {
    param([string]$Path,[ValidateSet('none','open','reveal')][string]$Action)
    if($Action -eq 'none' -or -not (Test-Path -LiteralPath $Path -PathType Leaf)){return $false}
    if($Action -eq 'open'){Start-Process -FilePath $Path;return $true}
    Start-Process -FilePath 'explorer.exe' -ArgumentList ('/select,"'+$Path+'"');return $true
}
