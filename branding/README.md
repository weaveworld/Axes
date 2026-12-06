# Axes artwork

`axes-concept.png` is the approved Axis Earth concept. Assets live in `windows/src/Axes.Desktop/Assets`:

1. `axes.png`: softer artwork for the window header and repository README.
2. `axes-app.png` / `axes.ico`: fuller globe with stronger blue/green contrast for the executable and window icon.
3. `axes-tray.png` / `axes-tray.ico`: bold, filled blue/white globe for light and dark notification areas.

The PNG assets were prepared with the built-in image generator. `asset-prompts.json` records the original
extraction prompts; `icon-visibility-prompts.json` records the dedicated small-icon refinements.
The tray loads Windows' small-icon size explicitly rather than scaling a default large icon a second time.

Run `./branding/Export-Icons.ps1` on Windows to package the PNGs as ICO files containing
16, 24, 32, 48, 64, 128 and 256 pixel images. The PNG source artwork is retained unchanged.
