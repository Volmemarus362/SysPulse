# Публикация SysPulse в winget, Scoop и бесплатная подпись кода (SignPath)

## 1. Бесплатная подпись кода (убираем предупреждение Windows SmartScreen)

Поскольку SysPulse распространяется под открытой лицензией **MIT**, проект может получить **бесплатный сертификат Authenticode** через [SignPath Foundation](https://signpath.org/) (так подписываются многие open-source утилиты под Windows):

1. Подайте заявку на https://signpath.org/ (требуется публичный GitHub-репозиторий с открытой лицензией, CI-сборка через GitHub Actions и политика безопасности `SECURITY.md` — всё это в SysPulse уже есть).
2. После одобрения добавьте шаг `signpath/github-action-submit-signing-request` в `.github/workflows/release.yml` для подписи `SysPulse.exe` (до упаковки) и `SysPulse-Setup-<ver>.exe` (до расчёта `SHA256SUMS.txt`: подпись меняет файл, и старые суммы перестанут совпадать).
3. Подписанный релиз быстро набирает репутацию Microsoft SmartScreen и перестаёт показывать синее окно «Unknown publisher».

## 2. Публикация в winget (`winget install Volmemarus362.SysPulse`)

Готовые манифесты лежат в папке `winget/`:
- `Volmemarus362.SysPulse.yaml`
- `Volmemarus362.SysPulse.installer.yaml`
- `Volmemarus362.SysPulse.locale.en-US.yaml`
- `Volmemarus362.SysPulse.locale.ru-RU.yaml`

После публикации релиза `v3.0.0` на GitHub Releases:
1. Скачайте `SHA256SUMS.txt` из опубликованного релиза `v3.0.0` и подставьте хеш файла `SysPulse-Setup-3.0.0.exe` в `InstallerSha256` в `winget/Volmemarus362.SysPulse.installer.yaml`. Не берите хеш из локальной папки `dist/`: у локальной сборки он другой.
2. Проверьте манифест: `winget validate .\winget\`
3. Отправьте PR в [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs) (или автоматически через `wingetcreate submit`).

## 3. Публикация в Scoop

Готовый манифест лежит в `scoop/syspulse.json` (с автообновлением по GitHub Releases и проверкой `SHA256SUMS.txt`). Подставьте реальный `hash` релиза и отправьте PR в `ScoopInstaller/Extras` или свой bucket.
