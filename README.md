# File Bank

A small black shelf for the edge of your Windows desktop. Drag the bar along an edge or leave it wrapped around a corner. When the shelf is open, drag its black margin to move it. The shelf shrinks as you drag. Hover to browse colored icons on a black panel and use the scrollbar to see more.

## Build and run

On 64-bit Windows with .NET Framework 4.x, open Windows PowerShell in the repository root and run

```powershell
cd source
.\build.ps1
.\FileBank.exe
```

Run `.\verify.ps1` from the same directory after building to check storage, drag and drop, scrolling, and docking. The UI tests briefly show a separate shelf and save test files under `source\work`.

To check that icons stay anchored as the panel opens, run `..\perf\reveal.ps1 -Exe .\FileBank.exe` from the source directory. This test uses a temporary bank and checks the rendered pixels on all four edges.

## Usage and completion alerts

Click the tab for a brief pulse. Double-click to check remaining quota and reset times. Drag the monitor by its header to place it anywhere on your desktop. File Bank remembers its position and keeps the bar on the screen edge. To bring the monitor back beside the bar, right-click the bar and choose Reset monitor placement. Double-click the bar again to return to files.

Select Codex or Antigravity to use your existing local sign-in. If prompted, choose Link account and finish signing in with the provider. File Bank checks for updated usage automatically. Claude and Gemini account quotas are unavailable.

When a local Codex turn finishes, a small bubble appears beside the bar and fades away without taking focus. Right-click the bar to turn notifications on or off. File Bank watches for new completion events in the local Codex sessions folder. Remote sessions and sessions without local event logs cannot trigger alerts. A finished turn does not guarantee that a build or task succeeded.

## Apple Music

Play a track in the Apple Music app for Windows. When Apple Music shares a track with Windows, the straight edge bar shows album art and animated bars. Hover to see the title, artist, and playback controls. Click the progress bar to seek when the track supports it. The player stays in place while you browse files. When the session ends, the shelf returns to files only.

## Using the shelf

- Drop files or folders on the bar, or hover over it and press **Ctrl+V**. Paste a screenshot or copied picture to save a PNG, or paste text to save a snippet with a preview. Pictures copied as files from Explorer keep their original format. You can also right-click the shelf to paste.
- Drag a snippet up to 32 MiB or a readable .txt file up to 1 MiB into an editor to insert plain text. Hold Shift as you start dragging a .txt file to upload it or copy it to the Desktop. Larger or unsupported .txt files drag as files by default. If an editor blocks text drops, right-click a snippet to copy its text and paste it into the editor.
- Hover over a card and press Delete to remove it immediately from the bank. Any original file outside the bank stays untouched.
- Scroll up over a picture thumbnail to enlarge it. Scroll down to zoom out, or move the pointer away to dismiss the preview. The wheel only controls picture zoom. When more items are available, drag the slim scrollbar or click along its track to browse them.
- When you drag an icon to empty Desktop space, File Bank clears the entry only after the copy finishes. The original source stays untouched. Use **Ctrl+C** to keep the entry when copying out.
- Drop onto empty Desktop space to place the icon near the pointer. Windows grid and auto-arrange settings can affect its final position. File Bank keeps both copies when names match. For example, a second `Report.pdf` becomes `Report (2).pdf`. This behavior applies only to drags from File Bank.
- Double-click a file card to locate its saved copy. Right-click for more options or to exit.

Icons turn gray during a drag or tracked Desktop copy. Failed, canceled, and unconfirmed drops restore the color and keep the item. Other Windows destinations must explicitly report a completed copy before the drag returns. Use Restore removed to recover recently confirmed external transfers. Browsers usually cannot report website upload completion through Windows drag and drop. After you verify success on the site, right-click the item and choose Remove from bank.

File Bank stores independent copies in `FileBankData` beside the executable. Keep that directory when moving or updating the app. Deleting it removes the saved copies and dock position.

Storage is limited by free disk space. File Bank skips whole drives, folders containing the bank, and items containing links or reparse points. Clipboard paste accepts Explorer items, pictures, and text.
