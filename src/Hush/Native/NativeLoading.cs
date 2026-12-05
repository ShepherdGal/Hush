using System.Runtime.InteropServices;

// Every native library Hush imports (kernel32, user32, msi, winsqlite3, bthprops.cpl ...) is a Windows file in System32. Hush can run as administrator,
// often as a portable copy in a folder anyone can write to, so a file with one of those names placed next to Hush.exe or in the current folder must never
// be loaded instead: this limits every [DllImport] in the app to System32.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
