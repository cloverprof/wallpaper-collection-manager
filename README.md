# Wallpaper Collection

这是个用 AI 制作的 Wallpaper Engine 外置管理程序。下了 2,000 多张壁纸，不分类就找不到想看的那张，这个程序就是为了解决这件事。分类也建议让 AI 帮你，毕竟关键词不全。项目附了一份[给 AI 的 Markdown 分类规则](docs/AI-Classification.md)。

不过，真的有神人能下 2,000 张壁纸吗？咦？是我？

## Overview

Wallpaper Collection is a companion app for Wallpaper Engine on Windows. It helps you find, tag, and organize wallpapers in your Steam Workshop library.

## Features

- The gallery groups wallpapers into folders by series, character, Workshop creator, or tag.
- Classification rules assign categories. You can also add custom tags.
- You can choose folder covers and switch between a gallery window and a compact sidebar.

## AI-assisted classification

Export your library metadata from **规则与数据** (Rules and Data). Give the export and the [AI classification guide](docs/AI-Classification.md) to your AI assistant. Review the returned rules. Then import the rules file from the same menu.

The release package includes `AI-Classification.md`.

## Requirements

The app requires Windows and Wallpaper Engine from Steam. The first release is in preparation.

## Credits

SpacervalLam developed the original Wallpaper Dock. [Upstream project](https://github.com/SpacervalLam/wallpaperdock)

Wallpaper Collection uses the [MIT License](LICENSE).
