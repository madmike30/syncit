Set WshShell = CreateObject("WScript.Shell")
app = WshShell.ExpandEnvironmentStrings("%LOCALAPPDATA%\Programs\SyncIt\SyncIt.exe")
If CreateObject("Scripting.FileSystemObject").FileExists(app) Then
    WshShell.Run Chr(34) & app & Chr(34), 0, False
Else
    MsgBox "SyncIt is not installed. Run the installer first.", vbExclamation, "SyncIt"
End If
