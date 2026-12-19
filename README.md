> **Экспериментальная версия BlockerROB.** Основана на [AnfieldCorsair/RobloxBlocker](https://github.com/AnfieldCorsair/RobloxBlocker) и распространяется по лицензии AGPL-3.0. Добавлены прототип ежедневного расписания и частичный журнал завершённых процессов. История не фиксирует попытки, остановленные IFEO, или сетевые попытки; защита не гарантирует устойчивость к действиям администратора. Инструкция и ограничения: [ПРОТОТИП.md](ПРОТОТИП.md). Изменения требуют проверки на Windows.

# Roblox Blocker

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Windows](https://img.shields.io/badge/Windows-10%2B-0078D4?logo=windows&logoColor=white)](https://www.microsoft.com/windows)
[![C#](https://img.shields.io/badge/C%23-Avalonia-239120?logo=csharp&logoColor=white)](https://learn.microsoft.com/dotnet/csharp/)
[![License: AGPL v3](https://img.shields.io/badge/License-AGPL--3.0-blue.svg)](LICENSE)

**Language / Язык:** [English](README.en.md) · [Русский](README.ru.md)

A Windows utility for managing Roblox process restrictions. It can terminate selected processes, block their network access with Windows Firewall, and prevent launch through Image File Execution Options (IFEO).

The interface defaults to English and includes a Russian language switch plus light/dark themes. Preferences are saved. The main window can be hidden to the system tray; its tray icon remains visible while the app is running.

See the language-specific README for features, requirements, build instructions, and limitations:

- [English documentation](README.en.md)
- [Документация на русском](README.ru.md)

## Important

Firewall and IFEO restrictions modify system settings and may remain active after the application exits. Review the limitations and cleanup guidance in the documentation before enabling them.

## License

[GNU Affero General Public License v3.0](LICENSE) (AGPL-3.0).
