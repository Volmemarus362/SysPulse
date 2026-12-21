# Сторонние компоненты SysPulse

SysPulse — самостоятельная программа SysPulse; перечисленные ниже проекты используются как отдельные компоненты и не заявляют об одобрении SysPulse.

| Компонент | Назначение | Лицензия / источник |
|---|---|---|
| .NET 9 Runtime, WPF, Windows Desktop Runtime | Платформа приложения; входит в self-contained сборку | MIT, © .NET Foundation and Contributors — https://github.com/dotnet/runtime |
| LibreHardwareMonitorLib 0.9.6 | Чтение датчиков температуры и питания через помощника | MPL-2.0 — https://github.com/LibreHardwareMonitor/LibreHardwareMonitor |
| System.Diagnostics.PerformanceCounter 9.0.0 | Счётчики производительности Windows | MIT — https://github.com/dotnet/runtime |
| System.Management 10.0.2 | Запросы WMI о модулях памяти и накопителях | MIT — https://github.com/dotnet/runtime |
| PresentMon 2.6.1 | Измерение FPS через ETW | MIT, © Intel Corporation — https://github.com/GameTechDev/PresentMon |
| PawnIO 2.2.0 | Драйвер доступа к датчикам, требуется LibreHardwareMonitor | GPL-2.0, © namazso — https://github.com/namazso/PawnIO , https://pawnio.eu/ |

## Файлы в Resources

- `Resources/PresentMon.exe` — немодифицированный официальный исполняемый файл PresentMon. Текст лицензии: `Resources/PresentMon-LICENSE.txt`.
- `Resources/PawnIO_setup.exe` — немодифицированный официальный установщик PawnIO 2.2.0. Текст лицензии и примечание: `Resources/PawnIO-LICENSE.txt`, `Resources/PawnIO-NOTICE.txt`.
- SHA-256 архивных копий и цифровые подписи фиксируются в разделе Releases и могут быть проверены командой `Get-AuthenticodeSignature`.

Исходные тексты сторонних проектов распространяются их авторами на собственных условиях; ссылки ведут к официальным репозиториям. SysPulse не изменяет перечисленные бинарные файлы.
