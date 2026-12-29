# File Bank

A small black shelf for the edge of your Windows desktop. Drag the bar along an edge or leave it wrapped around a corner. When the shelf is open, drag its black margin to move it. The shelf shrinks as you drag. Hover to browse colored icons on a black panel and scroll to see more.

## Build and run

On 64-bit Windows with .NET Framework 4.x, open Windows PowerShell in the repository root and run

```powershell
cd source
.\build.ps1
.\FileBank.exe
```

Run `.\verify.ps1` from the same directory after building to check storage, drag and drop, scrolling, and docking. The UI tests briefly show a separate shelf and save test files under `source\work`.

To check that icons stay anchored as the panel opens, run `..\perf\reveal.ps1 -Exe .\FileBank.exe` from the source directory. This test uses a temporary bank and checks the rendered pixels on all four edges.

## Using the shelf

- Drop files or folders on the bar, or click it and press **Ctrl+V** after copying items in Explorer.
- Drag an icon out to transfer the saved copy. A successful drop clears that entry from the bank. The original source stays untouched. Use **Ctrl+C** to keep the entry when copying out.
- Drop onto the Desktop background to keep both copies when names match. For example, a second `Report.pdf` becomes `Report (2).pdf`. This behavior applies only to drags from File Bank.
- Double-click to locate a saved copy. Right-click for more options or to exit.

Windows may report that another app accepted a drop before it finishes copying. If that app later skips the transfer, right-click the shelf and choose **Restore removed** to recover a recent entry.

File Bank stores independent copies in `FileBankData` beside the executable. Keep that directory when moving or updating the app. Deleting it removes the saved copies and dock position.

Storage is limited by free disk space. File Bank skips whole drives, folders containing the bank, and items containing links or reparse points. Clipboard paste accepts Explorer items.
