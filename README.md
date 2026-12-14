# Lingua Desktop

Lingua Desktop is a Windows desktop translator that places translated text over the text it reads on screen. It is a transparent, always-on-top WPF executable, not a browser page or local web server.

## Run and publish

Requires the .NET 10 SDK. From this directory:

```powershell
dotnet run
```

Create a self-contained Windows x64 desktop package with:

```powershell
dotnet publish -c Release -o bin\Release\DesktopPackage-20261210
```

The executable is written to `bin\Release\DesktopPackage-20261210\Lingua.Desktop.exe`. Keep the `tessdata` folder beside it when moving or distributing the executable. No .NET runtime install or web server is required on the desktop where it runs. The OCR native library may require the Microsoft Visual C++ 2026 x64 Redistributable.

## How it works

- Resumes scanning 50 milliseconds after a completed translation pass (an 80% shorter wait than the previous 250 milliseconds), downsizing very large screens before recognition.
- Uses bundled Tesseract OCR language models locally. Choose **Read as** to match the language on screen for better recognition.
- Sends recognized text (up to 500 UTF-8 bytes per text region) directly from the executable to the MyMemory translation API. This avoids browser `fetch`/CORS failures and does not send screenshots to the provider.
- Displays translations only inside the corresponding recognized text bounds in a transparent, click-through overlay; longer translations are scaled down to stay within those bounds. The control bar remains interactive; use **Pause overlay** to stop screen capture or close the app.
- Caches successful translations in memory. Translation requires internet access; provider, network, and timeout errors appear in the control bar.

Screen capture starts only after clicking **Start overlay** and stops with **Pause overlay** or when the app closes. OCR happens on the device, but recognized text is sent to MyMemory for translation. Do not use the app with sensitive on-screen content. Windows may exclude the overlay window from screen capture; if that feature is unavailable, the status bar reports it.

