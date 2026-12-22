# Excel Parts Scanner (PartScanner)

Windows desktop app (Avalonia 12, .NET 10) for quickly adding electronic parts to an Excel inventory.
Take a photo of a chip (webcam, HDMI-to-USB capture stick, file, clipboard or drag & drop) and the app:

1. reads the marking with a vision model and fills in type, category, package and a short description;
2. searches the web for the datasheet PDF and downloads it;
3. finds the pin-assignment page (also in scanned datasheets without a text layer) and reads the pin list;
4. writes the row into the inventory workbook and stores everything in `Datasheets\<type>\`
   (`<type>_datasheet.pdf`, `pinout.png`, `pinout.txt`, photo, `info.json`).

Parts without a part number (tube sockets, transformers, relays…) get a descriptive name instead, and no datasheet search.

## Recognition engines

| Engine | Cost | Notes |
|---|---|---|
| Local, [Ollama](https://ollama.com) (default) | free, offline | `ollama pull qwen3-vl:8b-instruct`. Use the **instruct** tag: the plain `qwen3-vl:8b` tag is a thinking model that can loop on long prompts. |
| Claude via Claude Code | your Claude subscription | Calls the locally installed `claude -p` CLI. |
| Claude API | pay per use | API key in Settings, or `ANTHROPIC_API_KEY` / `ant auth login`. |

## Workbook layout

Built for a workbook with these sheets:

- **Inventaris**: columns A–J = Kast, Lade, Vak, Locatie (formula), Categorie, Type / waarde, Behuizing, Aantal, Opmerking, Prijs/stuk. Formula columns are pre-filled down to row 3001.
- **Lijsten**: the dropdown lists (A = categories, B = packages).
- **Kasten**: the storage locations.

The app only writes plain values (Open XML SDK), never touches formulas, sets *full calculation on load*, and makes a timestamped backup in `backup\` before every save. New categories and packages are appended to **Lijsten**, so Excel's data validation keeps accepting the row. Close the workbook in Excel before saving.

## Build

```
cd PartScanner
dotnet run -c Release
```

Command line: `PartScanner.exe photo.jpg [datasheet.pdf]`.

Shortcuts: Space = capture + recognize · F5 = recognize · Ctrl+V = paste image · Ctrl+S = save · Ctrl+N = next part · Esc = cancel.

Settings are stored in `%APPDATA%\PartScanner\settings.json`.
