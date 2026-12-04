# JellyfinNormalizer

Scans Jellyfin libraries and normalizes media files. Currently it checks audio and subtitle
languages and can fix the primary track and remove unwanted tracks.

```
jfnorm configure      # interactive setup (URL, API key, languages, libraries, options)
jfnorm scan           # check every item; the report is saved automatically
jfnorm identify       # find the language of untagged (und) tracks; --apply writes the tags
jfnorm convert        # AVI -> MP4 (H.265 on the NVIDIA GPU if possible, AAC); --apply, --backup, --cpu
jfnorm convert-hi     # SDH/CC subtitles -> regular external .srt (text subtitles only); --apply, --item
jfnorm replace        # items with no wanted-language audio: ask Radarr/Sonarr for a release in that language; --apply deletes + re-downloads, --limit N
jfnorm identify --no-speech   # skip listening to untagged audio (on by default; local whisper.cpp, nothing uploaded)
jfnorm fix            # dry run of the changes
jfnorm fix --apply    # modify files (ffmpeg is downloaded automatically if missing)
jfnorm languages      # known language codes and their alternative tags
```

Languages are configured as three-letter codes (`eng`, `jpn`); common alternatives such as `en`,
`en-US` or `jp` found in files are mapped automatically. Run `jfnorm --help` for all options.

Track removal rewrites files (stream copy, no re-encode). Try a dry run first and use `--backup`.

## Installer

Every push builds a Windows x64 MSI in GitHub Actions (see `.github/workflows/build.yml`).
Pushing a tag like `v1.0.0` also publishes it as a GitHub release. The MSI installs `jfnorm.exe`
to Program Files and adds it to the system PATH.

## Dependencies

Nothing needs to be installed by hand. The app downloads what it needs on first use into
`%LOCALAPPDATA%\JellyfinNormalizer\tools`, pinned to exact versions and verified with SHA-256
(Microsoft's Visual C++ installer is checked for a valid Microsoft signature instead):

| Tool | Used for | When |
|---|---|---|
| ffmpeg | rewriting files, reading subtitle text | `fix --apply`, `identify` |
| MKVToolNix (`mkvpropedit`) | instant in-place MKV edits (Windows x64; elsewhere ffmpeg is used) | `fix --apply`, `identify --apply` |
| whisper.cpp + base model | identifying the language of untagged audio | `identify` (unless `--no-speech`) |
| Visual C++ runtime | needed by whisper.cpp; installed only if missing (one UAC prompt) | `identify` on Windows |

A copy already on PATH, or a path given with `--ffmpeg` / `--mkvpropedit`, is used instead.
