' Starts the hub app in the tray from the folder this script is in: bin\Hub.App.exe with data\ beside it. No fixed
' path (12-23), so the app runs from wherever this folder is; start this script by the folder's real path.
Set fso = CreateObject("Scripting.FileSystemObject")
here = fso.GetParentFolderName(WScript.ScriptFullName)
Set sh = CreateObject("WScript.Shell")
sh.Run """" & here & "\bin\Hub.App.exe"" --port 8070 --data """ & here & "\data"" --minimized", 1, False
