![Nager.FileCompress](/docs/banner.png)

# Nager.FileCompress

`Nager.FileCompress` is a lightweight, efficient Windows Service designed to automatically scan directories for images and optimize their file size to save storage space. 

The service processes images safely: it preserves original file metadata (creation/modification dates and EXIF data) and only replaces the original file if a significant storage reduction is achieved.

---

## Features

* **Background Automation:** Runs as a native Windows Service with zero user interaction required.
* **Parallel Processing**: The image engine decides how many files are processed at the same time (libvips: one file per CPU core, one thread per image), so the CPU is used fully without being parallelized twice. `MaxDegreeOfParallelism` can limit it further.
* **Smart Thresholding:** Only writes an optimized file if **more than 20% space savings** are achieved (configurable via `MinimumSavingsPercentage`).
* **Timestamp Preservation:** Keeps the exact same **Creation Date** and **Modification Date** as the original file.
* **Metadata Retention:** Uses **[libvips](https://www.libvips.org/)** (via [NetVips](https://github.com/kleisauke/net-vips)) for processing. Embedded **EXIF**, **XMP** and **ICC color profiles** remain intact, images are rotated according to their EXIF orientation.
* **Efficient Encoding:** JPEG is encoded with the **mozjpeg** optimizations (trellis quantization, optimized progressive scans), WebP with libwebp.
* **Safety Rules:** Truncated images, animated or multi-page images (GIF, WebP, TIFF) and files that are not images are never replaced. Only files with a JPEG, PNG, GIF, WebP or TIFF signature are decoded (the file extension alone is not trusted), and libvips loaders that are not hardened against malicious files (e.g. SVG) are blocked.
* **Flexible Format Output:** Supports conversion between image formats (e.g., converting to webp or maintaining jpeg) and custom quality settings.
* **Safe Mode:** Includes an `AnalyzeOnly` flag to simulate optimization and preview potential space savings without modifying files.

---

## Command Line Options (CLI)

`Nager.FileCompressService.exe` supports command-line parameters to streamline service administration directly through the binary.

> **Note:** Administrative privileges (Run as Administrator) are required for installing and uninstalling the service.

| Parameter | Alias | Admin Required | Description |
| --- | --- | --- | --- |
| `/install` | – | **Yes** | Registers `Nager.FileCompress` as an automatic Windows Service and immediately starts it. |
| `/uninstall` | – | **Yes** | Gracefully stops the running `Nager.FileCompress` service and removes it from the system. |
| `/help` | `/?` | No | Displays available command-line arguments and help information. |

---

## Configuration

The service is configured via the `appsettings.json` file. You can define the target directory, file types to scan, and the operational mode.

```json
{
  "Serilog": {
    "MinimumLevel": {
      "Default": "Information",
      "Override": {
        "Quartz": "Warning",
        "Microsoft.Hosting.Lifetime": "Information"
      }
    }
  },
  "FileProcessor": {
    "MaxDegreeOfParallelism": 0,
    "AnalyzeOnly": true,
    "HistoryStore": "Sqlite",
    "SourceDirectory": "C:\\Temp\\TestImageData",
    "ImageOptimizer": {
      "FileExtensions": [
        ".jpg",
        ".jpeg"
      ],
      "Quality": 80,
      "OutputFormat": "jpeg",
      "MinimumSavingsPercentage": 20,
      "KeepOriginal": true
    }
  }
}

```

### Configuration Options

| Key | Type | Description |
| --- | --- | --- |
| `FileProcessor.MaxDegreeOfParallelism` | `int` | `0` (default): the image engine decides how many files are processed at the same time (libvips: one per CPU core). A greater value is an upper limit, e.g. to keep CPU cores free for other applications. |
| `FileProcessor.AnalyzeOnly` | `bool` | If `true`, the service only calculates potential savings and logs them without modifying or deleting files. Set to `false` for active production optimization. |
| `FileProcessor.HistoryStore` | `string` | Where processed files are remembered: `Sqlite` (default) or `NtfsAds` (Windows/NTFS only), see [History Store](#history-store). |
| `FileProcessor.SourceDirectory` | `string` | The absolute path to the directory that should be scanned for images. |
| `FileProcessor.ImageOptimizer.FileExtensions` | `string[]` | An array of file extensions to include in the scan (e.g., `[".jpg", ".jpeg"]`). |
| `FileProcessor.ImageOptimizer.Quality` | `int` | The quality level for the optimized image (typically between `70` and `100`). |
| `FileProcessor.ImageOptimizer.OutputFormat` | `string` | The target format for the optimized image: `jpeg` or `webp` (case-insensitive). Any other value stops the service at startup. |
| `FileProcessor.ImageOptimizer.MinimumSavingsPercentage` | `double` | Minimum saving in percent an optimized file must exceed to be written (default `20`). |
| `FileProcessor.ImageOptimizer.KeepOriginal` | `bool` | If `true`, the optimized image is written next to the original as `name_optimized.ext` and the original is kept. If `false`, the original is replaced (see below). |

The configuration is validated at startup (e.g. `Quality` must be between 1 and 100), invalid settings are written to the log and the service stops.

### History Store

The service remembers every processed file (optimized, not worth it, unsupported or broken), together with its size and modification date, so it is not processed again every night. A changed file (e.g. replaced by a new photo with the same name) is processed again. Two stores are available:

| | `Sqlite` (default) | `NtfsAds` |
| --- | --- | --- |
| Storage | `compression_history.sqlite` next to the executable | NTFS alternate data stream `nagerfilecompress` of every processed file (`photo.jpg:nagerfilecompress`) |
| File system | any | Windows and NTFS only (or an SMB share that supports streams); rejected at startup on other systems |
| Renaming or moving files and folders | processed again (the path is the key; savings below `MinimumSavingsPercentage` are not written) | kept, the information travels with the file |
| Reinstalling or moving the service | history is lost unless the database file is copied | kept |
| Copying files to FAT32/exFAT, cloud storage, ZIP archives | not affected | the stream is lost, the file is processed again |
| Files are changed | no | a stream is added to every processed file; modification date and attributes (e.g. read-only) are kept |
| Inspect | any SQLite tool, table `CompressionHistory` | `Get-Content -Path .\photo.jpg -Stream nagerfilecompress` |
| Reset | delete `compression_history.sqlite` | `tools\Remove-NagerFileCompressStream.ps1 -TargetPath "D:\Images"` |

Use `NtfsAds` if the images are reorganized often (renamed or moved between folders) or the service is reinstalled without keeping its folder; otherwise use `Sqlite`, which does not touch the image files.
Switching the store starts with an empty history: all files are evaluated once more, already optimized files are usually below `MinimumSavingsPercentage` and stay unchanged.

---

## How it Works (Core Logic)

1. **Scan:** The service scans the `SourceDirectory` (including sub directories) for files matching `FileExtensions`. System folders, junctions and symbolic links are skipped, files that cannot be read are logged and skipped.
2. **Process:** Images are loaded and optimized using libvips. Truncated images and animated or multi-page images are skipped, transparent areas become white when converting to JPEG.
3. **Evaluate:** The service calculates the compression ratio:

$$\text{Percent Saved} = 100 - \left( \frac{\text{Compressed Size}}{\text{Original Size}} \times 100 \right)$$


4. **Apply:** If $\text{Percent Saved} > 20\\%$ (`MinimumSavingsPercentage`), the optimized file is written (unless `AnalyzeOnly` is `true`). It is first written to a temporary file with a unique name (`~nfc-{guid}.tmp`) in the same folder, so two images with the same name (`photo.jpg`, `photo.jpeg`) never share a file. Leftover temporary files (e.g. after a power failure) are removed on the next run. Then:
   * **Keep original** (`KeepOriginal: true`): the file is renamed to `name_optimized.ext`. An existing file with that name is never overwritten.
   * **Same format** (e.g. JPEG → JPEG): the optimized file replaces the original in one step, the file name (including the spelling of the extension, e.g. `.JPEG`) is kept. On Windows the permissions (ACL), attributes, creation time and alternate data streams of the original are kept. Read-only files are not changed.
   * **Format change** (e.g. JPEG → WebP): the optimized file gets the original name with the new extension (`photo.jpg` → `photo.webp`). The original is only deleted after this rename succeeded. If a file with the new name already exists, nothing is changed.
5. **Sync Metadata:** The **Creation Time** and **Last Write Time** (Modification Date) are copied from the original file onto the optimized file, **EXIF, XMP and ICC** data are kept by the encoder.
6. **Remember:** Every processed file is stored in the [History Store](#history-store) (default: `compression_history.sqlite` next to the executable), together with its size and modification date. Files that were optimized, not worth it, are not supported or cannot be decoded (e.g. truncated) are skipped on the next runs, until they change (e.g. replaced by a new photo with the same name).

---

## Installation

### 1. Install as a Windows Service

The easiest way is the built-in command (run as Administrator):

```cmd
Nager.FileCompressService.exe /install
```

Alternatively, open **Command Prompt (CMD) or PowerShell as Administrator** and use the native Windows Service Control (`sc.exe`) tool to register the service:

```cmd
sc.exe create "Nager.FileCompressService" binpath= "\"C:\Path\To\Your\Published\App\Nager.FileCompressService.exe\"" start= auto

```

*(Note: The space after `binpath=` and `start=` is strictly required by the `sc` command. Keep the escaped quotes `\"` around the path, otherwise a path containing spaces is an unquoted service path.)*

### 2. Start the Service

```cmd
sc.exe start "Nager.FileCompressService"

```

### 3. Uninstalling the Service

If you need to remove the service in the future, stop it first, then delete it:

```cmd
sc.exe stop "Nager.FileCompressService"
sc.exe delete "Nager.FileCompressService"

```

---

## Prerequisites & Dependencies

* **.NET 10.0 Runtime** (not required for the self-contained release package)
* **libvips** (`libvips-42.dll`, shipped next to the executable)

### Third-party licenses

The image processing is based on [libvips](https://github.com/libvips/libvips), which is licensed under the **LGPL-3.0-or-later** and dynamically linked: `libvips-42.dll` is shipped as a separate file and can be replaced. The licenses of libvips and its dependencies are listed in `THIRD-PARTY-NOTICES-libvips.md` in the release package.
