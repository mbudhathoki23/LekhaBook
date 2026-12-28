# Rudhra Lekha brand assets

<img src="../../src/RudhraLekha.UI/wwwroot/branding/rudhra_lekha_logo.png" alt="Rudhra Lekha" width="480" />

The logo pairs an indigo ledger with a teal check. The horizontal artwork was generated with OpenAI ImageGen on 2026-12-03. The square mark was cropped from the same artwork. [Generation prompt](PROMPTS.md)

| File | Used for |
|---|---|
| `rudhra_lekha_logo.png` | Transparent 1056 × 224 logo for documentation |
| `rudhra_lekha_logo_small.webp` | Transparent 528 × 112 copy for the sign-in and sign-up screens |
| `rudhra_lekha_mark.png` | Transparent 512 × 512 mark for native launcher icons, splashes, and WebView startup |
| `rudhra_lekha_mark_small.png` | Transparent 160 × 160 mark for the shared home link |
| `rudhra_lekha_icon.png` | 48 × 48 icon preview |
| `favicon.ico` | Browser tab icon |
| `apple_touch_icon.png` | 256 × 256 web touch icon |

The shared Razor project serves these files from `wwwroot/branding/`. The indigo app bar shows the mark on a white tile next to the live text wordmark. MAUI uses an opaque white background and an adaptive foreground scale of 0.75 for Android launcher masks.

## Refreshing browser icons

If the master mark changes, also export a fresh 160 × 160 transparent copy for the shared header. Build the Windows target and copy its generated browser derivatives into the branding folder before rebuilding the web app.

```powershell
dotnet build src/RudhraLekha.App -f net11.0-windows10.0.19041.0
$brandWindowsOutput = 'src/RudhraLekha.App/obj/Debug/net11.0-windows10.0.19041.0/win-x64/resizetizer/r'
$brandAssetFolder = 'src/RudhraLekha.UI/wwwroot/branding'
Copy-Item "$brandWindowsOutput/appicon.ico" "$brandAssetFolder/favicon.ico"
Copy-Item "$brandWindowsOutput/appiconLogo.targetsize-256.png" "$brandAssetFolder/apple_touch_icon.png"
Copy-Item "$brandWindowsOutput/appiconLogo.targetsize-48.png" "$brandAssetFolder/rudhra_lekha_icon.png"
dotnet build src/RudhraLekha.Web
```

The [November 26, 2026 native QA report](qa-2026-11-26/README.md) documents the brand used before Rudhra Lekha.
