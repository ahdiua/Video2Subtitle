<div align="center">

<img src="src/Video2Subtitle.App/Assets/AppIcon.png" width="96" alt="">

# Video2Subtitle

A Windows desktop app that turns raw video into bilingual subtitles

Cloud speech recognition → smart line splitting → LLM translation → line-by-line review → ASS / SRT export

[简体中文](README.md) | English

<br>

<img src="docs/images/editor.png" alt="Review page: full-length and zoomed waveform timelines at the top, the subtitle table on the left, and the embedded player with details of the current line on the right">

<sub>The Review page with real output from an anime episode. Drag cue edges on the waveform; the player on the right shows the bilingual subtitles live. Red dots mark lines that need attention. The selected line is a recognition error the model caught while translating: 「櫻井」 should be 「差ぐらい」.</sub>

</div>

<br>

Built mainly for adding Chinese subtitles to Japanese anime and films, it also handles English and Chinese lectures.

- **Recognition**: MAI-Transcribe-2.5, with a timestamp for every word.
- **Translation**: reads the whole film first to collect characters and terms, then translates.
- **Review**: edit lines while watching the picture on the Review page.

The interface is available in English and Chinese. Translation currently targets Simplified or Traditional Chinese.

## Features

- **Accurate timing**
  - Calls MAI-Transcribe-2.5 through OpenRouter to get start and end times for every word.
  - Long videos are cut at silences into chunks of about 5 minutes and recognized in parallel.
  - Chunk boundaries are merged with no duplicated or missing words.
- **Lines split like a fansub group**
  - Pre-splits at pauses and sentence-ending punctuation.
  - An LLM then inserts break points. It may only add breaks, never change a character, and the app checks this character by character.
  - Rules enforce length and duration limits as a final pass.
  - Start and end times are snapped to speech boundaries and adjusted for minimum and maximum display time and minimum gaps.
- **Context-aware translation**
  - Reads the whole film first to produce a synopsis, character names and a glossary. You can edit all of these on the Glossary page.
  - Translates in order, in batches, each batch carrying the lines already translated before it.
  - Names, forms of address and tone stay consistent.
- **Easy review**
  - Edit source text, translations and times directly in the table.
  - Drag cue start and end points on the waveform. They snap to word boundaries, speech onsets and neighboring cues.
  - Merge, split and delete are all undoable.
  - Lines that are too long, too fast to read, or likely misrecognized are flagged; press F8 to jump between them.
  - Retranslate just the lines you are unhappy with, optionally with a short note to the model.
- **Smart notes**
  - Adds a short note for allusions, obscure concepts, wordplay and cultural background, shown in a corner of the picture without covering the dialogue.
  - Three levels (Essential, Standard, Detailed), off by default. On the Review page you can add or edit notes, or have the model generate one for a single line.
- **Watch while you edit**
  - With [mpv.net](https://github.com/mpvnet-player/mpv.net) installed, videos play right inside the Review page.
  - Click a line to jump to it; edits show up in the picture immediately.
  - You can also open an external mpv window to watch full screen.
- **Choose your own models**
  - Line splitting, film analysis and translation can each use a different provider and model.
  - Supports OpenRouter, Gemini AI Studio, Vertex AI, and any OpenAI-compatible endpoint: DeepSeek, SiliconFlow, Alibaba Cloud Model Studio, Moonshot, or local Ollama and LM Studio.
- **Cheap and resumable**
  - Every step is cached, so an interrupted run resumes where it stopped. Changing a setting reruns only the affected parts.
  - Supports the Gemini Flex tier and Vertex batch translation, both at half price.
  - Set a cost limit per run; the amount spent so far is always visible.
- **English and Chinese interface**: follows the system language by default and can be switched in Settings. The interface language does not affect the subtitles' source or target language.
- **Proxy**: follows the system proxy by default. You can also set an HTTP or SOCKS5 proxy in Settings (domain names are resolved by the proxy).
- **Command line**: `v2s` shares the same core as the app, which is handy for batch jobs and troubleshooting. It is also available for Linux.

| Project page | Glossary page |
|---|---|
| ![Project page](docs/images/project.png) | ![Glossary page](docs/images/bible.png) |

The screenshots show the Chinese interface.

## Requirements

| Item | Notes |
|---|---|
| OS | App: Windows 10 1809 or later, x64. The command-line tool `v2s` is also available for Linux (x64, arm64) |
| ffmpeg | Needs `ffmpeg` and `ffprobe` on PATH, or set their paths in Settings |
| OpenRouter API key | Required for speech recognition |
| Language models | OpenRouter by default, sharing the speech recognition key. Can be switched to any OpenAI-compatible endpoint, Gemini AI Studio or Vertex AI |
| mpv.net (optional, Windows only) | Embedded preview uses its bundled `libmpv-2.dll`. Without it you can preview in an external mpv window, or skip preview |
| Fonts (optional) | For the interface, [MiSans](https://hyperos.mi.com/font/) and [Noto Sans JP](https://fonts.google.com/noto/specimen/Noto+Sans+JP) (for Japanese source text) are recommended. Install the static fonts, not the variable ones whose file names contain `VF` or `VariableFont`. Without them the app uses the built-in Microsoft YaHei and Yu Gothic. For subtitle fonts, see "Subtitle styles" in the [user guide](docs/usage.md) (in Chinese) |

For setting up each service and typical costs, see [Services, keys and costs](docs/services.md) (in Chinese).

## Installation

Download either of the following from the Releases page:

- **Installer** `Video2Subtitle-<version>-win-x64-setup.exe`: choose "Install for all users" (requires administrator rights, installs to Program Files) or "Install for me only" (no administrator rights needed).
- **Portable** `Video2Subtitle-<version>-win-x64.7z`: extract and run `Video2Subtitle.App.exe`. Windows 11 can extract it directly; Windows 10 needs [7-Zip](https://www.7-zip.org/).

Notes:
- Both are self-contained, so you don't need to install .NET. The command-line tool `v2s.exe` is in the same folder.
- The app is not code-signed, so Windows may show "Windows protected your PC" on first launch. Click "More info" → "Run anyway".
- Settings and project data are stored in `%LOCALAPPDATA%\Video2Subtitle` and are kept when you uninstall.

**Linux (command line only)**: download `v2s-<version>-linux-x64.tar.gz` or `v2s-<version>-linux-arm64.tar.gz`, extract it and run the `v2s` inside:

```sh
tar -xzf v2s-<version>-linux-x64.tar.gz
./v2s-<version>-linux-x64/v2s doctor
```

- These are self-contained too, so you don't need to install .NET. To run `v2s` from any folder, add the extracted folder to PATH, or create a symbolic link to it in a folder that is already on PATH.
- The system ICU library (`libicu`) is required. Most distributions include it.
- There is no graphical interface. With the default settings you only need the `OR_API` environment variable and ffmpeg. For changing models and the location of the settings file, see [Command line](docs/cli.md) (in Chinese).

**macOS**: the code has been adapted, but we have no way to test it, so no package is provided yet. To try it, build it yourself on an Apple silicon Mac as described under "打包发布" in the [development guide](docs/development.md) (in Chinese).

To build it yourself, see the [development guide](docs/development.md) (in Chinese).

## Quick start

1. **Set your OpenRouter API key** in either way:
   - add an `OR_API` system environment variable; or
   - paste the key in Settings → Speech recognition. It is encrypted with your Windows account before being saved.
2. **Choose language models (optional)**: everything goes through OpenRouter by default, with `google/gemini-4-argon` for translation and analysis and the cheaper `google/gemini-3.5-flash-lite` for line splitting. To use other services, pick a provider for each purpose in Settings → Language models, for example DeepSeek for translation and a local Ollama model for line splitting.
3. **Process**: drop a video onto the Project page, check the audio track, languages and preset, then click "Start processing".
4. **Review and export**: when processing finishes, check each line on the Review page, then export. By default the subtitles are saved next to the video with the same name, so players load them automatically.

See the [user guide](docs/usage.md) (in Chinese) for full details on every page.

## Documentation

The detailed docs are currently in Chinese only.

- [User guide](docs/usage.md): features of each page, keyboard shortcuts, export options and the preview player
- [Services, keys and costs](docs/services.md): configuring speech recognition and language models, batch and Flex, cost control
- [Command line](docs/cli.md): the `v2s` subcommands
- [Development guide](docs/development.md): building, testing, code structure and pipeline design

## Acknowledgements

- [VideoCaptioner](https://github.com/WEIFENG2333/VideoCaptioner) (GPL-3.0): the original inspiration for this project; the ASS subtitle style presets come from it.
- [Silero VAD](https://github.com/snakers4/silero-vad) (MIT): voice activity detection model.
- [mpv](https://mpv.io/) and [mpv.net](https://github.com/mpvnet-player/mpv.net): preview playback.
- Licenses of third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## License

[GPL-3.0](LICENSE)
