# JellyfinNormalizer

Scans Jellyfin libraries and normalizes media files. Currently it checks audio and subtitle
languages and can fix the primary track and remove unwanted tracks.

```
jfnorm configure      # interactive setup (URL, API key, languages, libraries, options)
jfnorm scan           # check every item; the report is saved automatically
jfnorm identify       # find the language of untagged (und) tracks; --apply writes the tags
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
