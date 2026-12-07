# Installer assets

| File | What it is |
| --- | --- |
| `app.ico` | **Placeholder** application icon (blue rounded square with a white envelope outline; 16, 24, 32, 48, 64 and 256 pixel images). Used for the Add/Remove Programs entry and the Start-menu shortcut. |
| `make-icon.py` | The script that generated `app.ico` (Python 3, standard library only). Run `python3 installer/assets/make-icon.py` to regenerate it. |

`app.ico` was generated programmatically by `make-icon.py`; it is not artwork from a designer and
carries no third-party rights. Replace it with the real product icon before a public release: the
installer project uses whatever `installer/assets/app.ico` contains, and builds without an icon
when the file is absent.

Validation performed on the build host (Linux): the generated file was identified by `file(1)` as
an "MS Windows icon resource - 6 icons" and opened successfully with Pillow. It has not yet been
viewed in Windows.
