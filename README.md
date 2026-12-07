![Nager.FileCompress](/docs/banner.png)

# Nager.FileCompress

`Nager.FileCompress` is a lightweight, efficient Windows Service designed to automatically scan directories for images and optimize their file size to save storage space. 

The service processes images safely: it preserves original file metadata (creation/modification dates and EXIF data) and only replaces the original file if a significant storage reduction is achieved.

---

## Features

* **Background Automation:** Runs as a native Windows Service with zero user interaction required.
* **Parallel Processing**: Configurable degree of parallelism to optimize performance on multi-core systems.
* **Smart Thresholding:** Only writes an optimized file if **more than 20% space savings** are achieved (configurable via `MinimumSavingsPercentage`).
* **Timestamp Preservation:** Keeps the exact same **Creation Date** and **Modification Date** as the original file.
* **Metadata Retention:** Uses **[libvips](https://www.libvips.org/)** (via [NetVips](https://github.com/kleisauke/net-vips)) for processing. Embedded **EXIF**, **XMP** and **ICC color profiles** remain intact, images are rotated according to their EXIF orientation.
* **Efficient Encoding:** JPEG is encoded with the **mozjpeg** optimizations (trellis quantization, optimized progressive scans), WebP with libwebp.
* **Safety Rules:** Truncated images, animated or multi-page images (GIF, WebP, TIFF) and files that are not images are never replaced.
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
    "MaxDegreeOfParallelism": 4,
    "AnalyzeOnly": true,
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
| `FileProcessor.MaxDegreeOfParallelism` | `int` | Defines the maximum number of files processed in parallel. |
| `FileProcessor.AnalyzeOnly` | `bool` | If `true`, the service only calculates potential savings and logs them without modifying or deleting files. Set to `false` for active production optimization. |
| `FileProcessor.SourceDirectory` | `string` | The absolute path to the directory that should be scanned for images. |
| `FileProcessor.ImageOptimizer.FileExtensions` | `string[]` | An array of file extensions to include in the scan (e.g., `[".jpg", ".jpeg"]`). |
| `FileProcessor.ImageOptimizer.Quality` | `int` | The quality level for the optimized image (typically between `70` and `100`). |
| `FileProcessor.ImageOptimizer.OutputFormat` | `string` | The target format for the optimized image: `jpeg` or `webp` (case-insensitive). Any other value stops the service at startup. |
| `FileProcessor.ImageOptimizer.MinimumSavingsPercentage` | `double` | Minimum saving in percent an optimized file must exceed to be written (default `20`). |
| `FileProcessor.ImageOptimizer.KeepOriginal` | `bool` | If `true`, the optimized image is written next to the original as `name_optimized.ext` and the original is kept. If `false`, the original is replaced (see below). |

The configuration is validated at startup (e.g. `Quality` must be between 1 and 100), invalid settings are written to the log and the service stops.

---

## How it Works (Core Logic)

1. **Scan:** The service scans the `SourceDirectory` (including sub directories) for files matching `FileExtensions`. System folders, junctions and symbolic links are skipped, files that cannot be read are logged and skipped.
2. **Process:** Images are loaded and optimized using libvips. Truncated images and animated or multi-page images are skipped, transparent areas become white when converting to JPEG.
3. **Evaluate:** The service calculates the compression ratio:

$$\text{Percent Saved} = 100 - \left( \frac{\text{Compressed Size}}{\text{Original Size}} \times 100 \right)$$


4. **Apply:** If $\text{Percent Saved} > 20\\%$ (`MinimumSavingsPercentage`), the optimized file is written (unless `AnalyzeOnly` is `true`). With `KeepOriginal: false` the original is replaced:
   * **Same format** (e.g. JPEG → JPEG): the optimized file replaces the original in one step, the file name (including the spelling of the extension, e.g. `.JPEG`) is kept.
   * **Format change** (e.g. JPEG → WebP): the optimized file gets the original name with the new extension (`photo.jpg` → `photo.webp`). The original is only deleted after this rename succeeded. If a file with the new name already exists, nothing is changed.
5. **Sync Metadata:** The **Creation Time** and **Last Write Time** (Modification Date) are copied from the original file onto the optimized file, **EXIF, XMP and ICC** data are kept by the encoder.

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
