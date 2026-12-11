# Starlit DeskExif

A Windows desktop tool that removes metadata from JPEG, PNG, WebP, GIF and PDF files locally. Inspired by [ExifCleaner](https://github.com/sztheory/exifcleaner). The interface is in Turkish.

## Run

Download the Windows x64 ZIP from [Releases](../../releases), extract the entire folder, and open **Starlit.DeskExif.exe**. Keep the bundled `tools` directory next to the executable.

1. Drop files or folders into the window. Folder intake scans subfolders and skips symbolic links and unsupported formats.
2. Choose a destination or keep each original's folder. Keep the photo orientation if needed. ICC profiles are removed by default and can be retained.
3. Select **Temiz kopya oluştur**. Select a completed row to review removed and retained tags or reveal its output in Explorer.

Each result is saved as a separate `-clean` copy. If that filename exists, the app adds a number. Files that fail verification are reported in the queue and produce no export.

## Format behavior

- JPEG, PNG, WebP and GIF are processed with ExifTool without re-encoding image data. Rendering data, including PNG cICP color signaling, can remain. Keeping the ICC profile can also retain device-specific information stored in that profile.
- PDF processing rewrites the document with qpdf and verifies that the output has no document information dictionary or referenced XMP metadata. Encrypted, signed, and attachment-bearing PDFs are excluded. Visible content, form values, annotations, and metadata inside images or other embedded content are outside this operation.
- The source file retains its original name and content. Keep filenames and visible content in mind when sharing files. TIFF, HEIC, AVIF, camera RAW and video formats are outside this release.

## Build and test

Use a supported .NET SDK on Windows with PowerShell 7. Run the packaging script to download the pinned and SHA-256-checked engines, run regression tests against them, and create the Windows x64 ZIP and checksum in `dist`.

```powershell
pwsh -File ./package.ps1
```

Starlit DeskExif source is GPL-3.0-only. Bundled engines have their own licenses and notices. [Third-party notices](THIRD-PARTY.md)
