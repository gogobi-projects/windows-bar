# File Bank

A small black shelf for the edge of your Windows desktop. Drag the bar along an edge or leave it wrapped around a corner. Hover to browse monochrome previews and scroll to see more.

## Build and run

On 64-bit Windows with .NET Framework 4.x, open Windows PowerShell in the repository root and run

```powershell
cd source
.\build.ps1
.\FileBank.exe
```

Run `.\verify.ps1` from the same directory after building to check storage, drag and drop, scrolling, and docking. The UI tests briefly show a separate shelf and save test files under `source\work`.

## Using the shelf

- Drop files or folders on the bar, or click it and press **Ctrl+V** after copying items in Explorer.
- Drag an icon back into Explorer to copy it out. **Ctrl+C** copies the selected item.
- Double-click to locate a saved copy. Right-click for more options or to exit.

File Bank stores independent copies in `FileBankData` beside the executable. Keep that directory when moving or updating the app. Deleting it removes the saved copies and dock position.

Storage is limited by free disk space. File Bank skips whole drives, folders containing the bank, and items containing links or reparse points. Clipboard paste accepts Explorer items.
