# 7Rar

A file archiver for Windows, based on [7-Zip](https://www.7-zip.org/) 26.07 by Igor Pavlov, with a WinUI 3 interface, a Windows 11 context menu and recovery data.

![An archive in 7Rar](docs/images/archive.png)

7Rar is an independent fork. It is not made or supported by the author of 7-Zip, and it is not related to WinRAR or RARLAB. It can open and extract RAR archives, but it cannot create them.

## Features

- **Formats:** creates 7z, ZIP, TAR, GZ, BZ2, XZ and WIM. Extracts these and RAR, CAB, ISO, ARJ, LZH, ZST and many others.
- **Interface:** tabs, dark and light themes, drag and drop, a folder tree, and a queue of background tasks with pause and priority.
- **Windows 11 context menu:** 7Rar is in the main menu, not under "Show more options".
- **Recovery records** for 7z and ZIP, **recovery volumes** for split archives, and **repair** of damaged archives.
- **Batch processing:** compress, extract, test or convert many archives.
- **Automatic backups:** on a schedule, with a limit on the number of copies.
- **Profiles and passwords:** saved compression settings, and a password list encrypted for your Windows account.
- **Security settings:** temporary files are deleted, "downloaded from the Internet" marks are passed to extracted files, and dangerous file types can be blocked.
- **GPU compression** for ZIP (Direct3D 11).

![Settings](docs/images/settings.png)

## Install

7Rar needs 64-bit Windows 10 (version 2004) or Windows 11. Run `7Rar-Setup-x64.exe`. For a silent installation, use `/S`, and `/D=path` to choose the folder.

The installer is not signed, so SmartScreen can show a warning. It adds 7Rar to "Open with" and does not change your current file associations. The Windows 11 menu is registered for the account that runs the installer.

## Build

1. Install Visual Studio 2022 with **Desktop development with C++** (with a Windows 11 SDK) and **.NET desktop development** (.NET 9 SDK).
2. Open `7Rar.sln`, select **Release** and **x64**, and build the solution.

The program and the installer `7Rar-Setup-x64.exe` are in `build\Release`. The first build downloads the Windows App SDK from NuGet. From a command line:

```
msbuild 7Rar.sln -restore -m -p:Configuration=Release -p:Platform=x64
```

Tests, after the build:

```
build\tests\Release\CoreTests.exe
build\tests\Release\ShellTests.exe build\Release\7RarShell.dll "" C:\path\file.zip
```

The first one creates, damages, repairs and extracts real archives. The second one lists the commands that Explorer shows for a file.

## Source code

| Folder | Contents |
| --- | --- |
| `src/App` | WinUI 3 program: `Core` (engine calls, tasks, backups) and `UI` |
| `src/Engine` | The code of 7-Zip, recovery data, GPU compression and the shell extension |
| `src/Installer` | Setup, uninstaller, the menu package and the packing script |
| `projects` | C++ projects |
| `tests` | Tests |

## Limits

- **Recovery data** restores damage only up to its size. Without it, repair saves only the files that are still good.
- **GPU compression** is made for speed. On a GTX 1650 it compressed test data at 114 MB/s instead of 13 MB/s for the usual level 5, but the result was larger (28% of the original size instead of 24%). The same fast method on the processor reached about 70-75% of the GPU speed.
- **Overwriting temporary files** is not reliable on SSDs. Use disk encryption for real protection.
- The interface is only in English.

## License

GNU LGPL 2.1 or later, as 7-Zip. The code for RAR archives also has the unRAR restriction: it may not be used to develop a RAR (WinRAR) compatible archiver. See [LICENSE](LICENSE), [docs/License.txt](docs/License.txt) and [docs/unRarLicense.txt](docs/unRarLicense.txt).
