# N.P.C.2 interface translations

This folder holds the text of N.P.C.2's windows, buttons, messages, Run log and help, one file
per language. Choose the language in **Settings > Display Settings > Interface language**, then
restart N.P.C.2.

| File | Language |
|---|---|
| `en.json` | English (the original every translation is made from) |
| `de.json` | Deutsch |
| `it.json` | Italiano |
| `es-ES.json` | Español (España) |
| `es-MX.json` | Español (México) |
| `fr.json` | Français |
| `pl.json` | Polski |
| `pt-BR.json` | Português (Brasil) |
| `zh-Hant.json` | 繁體中文 |
| `ru.json` | Русский |
| `ja.json` | 日本語 |
| `cs.json` | Čeština |
| `hu.json` | Magyar |
| `da.json` | Dansk |
| `fi.json` | Suomi |
| `el.json` | Ελληνικά |
| `nb.json` | Norsk (bokmål) |
| `sv.json` | Svenska |
| `tr.json` | Türkçe |
| `ar.json` | العربية |
| `ko.json` | 한국어 |
| `th.json` | ไทย |
| `zh-Hans.json` | 简体中文 |
| `uk.json` | Українська |
| `he.json` | עברית |

The first translations were made by machine (Claude) and may read awkwardly in places.
**Corrections from native speakers are very welcome.**

## Correcting a translation

1. Open your language's file in a text editor that saves UTF-8 (Notepad, Notepad++, VS Code).
2. Find the text. Each entry looks like this:

   ```json
   "Settings.Display.InterfaceLanguage.Label": {
     "en": "Interface language:",
     "tr": "界面语言："
   },
   ```

   - The name on the first line (the **key**) tells N.P.C.2 where the text goes. Do not change it.
   - `en` is the English the translation was made from. Do not change it.
   - `tr` is the translation. **Change only this.**
3. Save, restart N.P.C.2, and look at your change.

If N.P.C.2 cannot read the file (for example a missing `"` or `,`), it shows English and writes
the reason next to the Interface language dropdown. A comma after the last entry and `//` comments
are allowed.

### Rules for `tr`

- **Placeholders** such as `{0}` and `{1}` are filled in by N.P.C.2 with a name, a number or a path.
  Keep every one of them; you may move them within the sentence. Example:
  `"en": "Imported {0} NPC selections."` → `"tr": "已导入 {0} 个 NPC 选择。"`
- `\n` is a line break and `\"` is a quotation mark. Keep `\n` where the English has it.
- In the help texts (keys starting with `Help.`), `**bold**`, `` `code` ``, a line starting with
  `- ` (a bullet) and blank lines between paragraphs (`\n\n`) are formatting. Keep them.
- Names of Skyrim mods, plugin files (`.esp`, `.esm`), record types and other programs
  (SkyPatcher, Recast, SPID, Mod Organizer 2...) stay as they are.
- An empty `tr` (`"tr": ""`) shows the English. That is better than a wrong translation.

### When N.P.C.2 is updated

When the English of an entry changes, the old translation stops showing (you see English
instead), because it may no longer say the same thing. The next update of the file marks such
entries with the previous translation in `old_tr`, so you can adapt it. New entries arrive with an
empty `tr`.

### Sending a correction

Post the corrected file, or just the entries you changed, on N.P.C.2's Nexus Mods page or as a
GitHub pull request, so everyone gets it in the next version.

## For developers

- Write every interface text in `en.json` and look it up by key: `L.T("Key")`,
  `L.F("Key", arg0, arg1)` for `{0}`/`{1}`, and `Text="{loc:T Key}"` in XAML
  (`xmlns:loc="clr-namespace:NPC_Plugin_Chooser_2.Localization"`). For a bound value inside the
  text use `Converter={x:Static loc:LocFormat.Instance}, ConverterParameter=Key`.
- Keys are `<Area>.<Thing>`, e.g. `Mods.ImportEmpty.Message`; sorted alphabetically in the files.
- Help topics (`HelpTopicCatalog`) and enum `[Description]`s keep their English in code; their keys
  are made by `LocalizationCatalog`.
- Do not translate anything that is saved to a file or plugin, compared with stored data, or sent
  to another program: settings values, plugin descriptions, SkyPatcher/Recast/SPID lines, log
  files meant for bug reports.
- `LocalizationCatalogTests` fails when code uses a key that `en.json` lacks, or a translation has
  different placeholders than its English, and lists missing and outdated translations. To bring
  every language file up to date with the English (adds new keys with an empty `tr`, removes
  deleted ones, moves outdated translations to `old_tr`), run:

  ```powershell
  $env:NPC2_SYNC_TRANSLATIONS = "1"; dotnet test "Tests/NPC Plugin Chooser 2.Tests.csproj" --filter LocalizationCatalogTests; Remove-Item Env:NPC2_SYNC_TRANSLATIONS
  ```
