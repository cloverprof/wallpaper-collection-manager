# Optional desktop refraction for WallArchivist

The WinUI application builds normally without this module. The optional x64 renderer uses the MIT-licensed [rf-glass](https://github.com/gelenmedya/rustyfiles/tree/b8cf0b581fc3df214bc77757a590cfe22c87eea3/crates/rf-glass) crate directly. RustyFiles is not required at runtime.

On a Windows x64 build machine with Git and Rust, run `./native/WallGlass/Build.ps1` in PowerShell before publishing the WinUI project for `win-x64`. The script checks out the pinned crate in an ignored sparse checkout, builds the C ABI bridge using Cargo.lock and places the result in `bin/win-x64/`. The project copies the renderer and notices into the application directory on build and publish. Use a clean output directory if publishing without the renderer.

The renderer is disabled by default. Choose Materials → Liquid glass → RustyFiles refraction to allow local GPU sampling of the live desktop. On supported Windows 11 machines this uses a Windows Graphics Capture session that excludes the app itself. The alternative Desktop Duplication path may exclude the window from other captures too. The settings pane reports the active mode. The app never writes or transmits captured frames. Hiding the app, enabling low memory mode, switching materials or exiting detaches the native backdrop. If the module is absent or cannot start, the application uses system blur with an in-app refracted header.

The upstream shader is compiled at build time by the crate. See NOTICES.txt for copyright and license notices. The DLL is generated locally. The reviewed revision is pinned in Build.ps1.
