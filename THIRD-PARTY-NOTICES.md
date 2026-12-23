# Сторонние компоненты SysPulse

SysPulse — самостоятельная программа SysPulse; перечисленные ниже проекты используются как отдельные компоненты и не заявляют об одобрении SysPulse.

| Компонент | Назначение | Лицензия / источник |
|---|---|---|
| .NET 9 Runtime, WPF, Windows Desktop Runtime | Платформа приложения; входит в self-contained сборку | MIT, © .NET Foundation and Contributors — https://github.com/dotnet/runtime |
| LibreHardwareMonitorLib 0.9.6 | Чтение датчиков температуры и питания через помощника | MPL-2.0 — https://github.com/LibreHardwareMonitor/LibreHardwareMonitor |
| System.Diagnostics.PerformanceCounter 9.0.0 | Счётчики производительности Windows | MIT — https://github.com/dotnet/runtime |
| System.Management 10.0.2 | Запросы WMI о модулях памяти и накопителях | MIT — https://github.com/dotnet/runtime |
| HidSharp 2.6.4 | Доступ к HID-устройствам, зависимость LibreHardwareMonitor | Apache-2.0 — https://www.zer7.com/software/hidsharp |
| BlackSharp.Core 1.0.7, DiskInfoToolkit 1.1.2, RAMSPDToolkit-NDD 1.4.2 | Сведения о накопителях и памяти, зависимости LibreHardwareMonitor | MPL-2.0 — https://github.com/Blacktempel |
| Mono.Posix.NETStandard 1.0.0 | Зависимость LibreHardwareMonitor | MIT — https://github.com/mono/mono |
| System.IO.Ports, System.CodeDom, System.Threading.AccessControl 10.x | Зависимости LibreHardwareMonitor и WMI | MIT — https://github.com/dotnet/runtime |
| PresentMon 2.6.1 | Измерение FPS через ETW | MIT, © Intel Corporation — https://github.com/GameTechDev/PresentMon |
| PawnIO 2.2.0 | Драйвер доступа к датчикам, требуется LibreHardwareMonitor | GPL-2.0, © namazso — https://github.com/namazso/PawnIO , https://pawnio.eu/ |

## Файлы в Resources

- `Resources/PresentMon.exe` — немодифицированный официальный исполняемый файл PresentMon. Текст лицензии: `Resources/PresentMon-LICENSE.txt`.
- `Resources/PawnIO_setup.exe` — немодифицированный официальный установщик PawnIO 2.2.0. Текст лицензии и примечание: `Resources/PawnIO-LICENSE.txt`, `Resources/PawnIO-NOTICE.txt`.
- Цифровые подписи обоих файлов можно проверить командой `Get-AuthenticodeSignature`. Архив и установщик SysPulse, в которые они входят, сверяются по `SHA256SUMS.txt` релиза.

Исходные тексты сторонних проектов распространяются их авторами на собственных условиях; ссылки ведут к официальным репозиториям. SysPulse не изменяет перечисленные бинарные файлы.
