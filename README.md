# LanDrive

Клиент **SFTP**, **SCP**, **FTP/FTPS**, **WebDAV**, **Dropbox**, **OneDrive**, [**LanMirror**](https://github.com/alexsys87/LanMirror) и любых облаков **rclone** для Windows,
который подключает серверы **как диски в Проводнике** (через [WinFsp](https://winfsp.dev/)) и **сам переподключается**,
когда сервер пропадает и снова появляется. Интерфейс — WPF (.NET 8 и .NET 10) в стиле Fluent
([WPF-UI](https://github.com/lepoco/wpfui)), светлая/тёмная тема, английский и русский языки.

## Возможности

**Протоколы**
- **SFTP** (SSH.NET): пароль, `keyboard-interactive`, закрытые ключи OpenSSH/PuTTY с паролем; произвольный доступ к файлам,
  `statvfs` для свободного места, keep-alive. Ключ сервера проверяется по отпечатку SHA-256: при первом подключении
  LanDrive показывает отпечаток и подключается только после подтверждения; если ключ потом изменится — остановится.
- **SCP** для серверов без SFTP (роутеры, встраиваемый Linux): файлы передаются по scp, папки читаются и меняются
  командами оболочки (`find`/`stat`, `mkdir`, `mv`, `rm`, `df`), как в режиме SCP у WinSCP; поддерживается BusyBox.
- **FTP и FTPS** (FluentFTP): явный и неявный TLS, пассивный и активный режим, кодировка имён (UTF-8, Windows-1251,
  CP866, KOI8-R), пул соединений — Проводник может читать несколько файлов сразу. Самоподписанный сертификат можно
  принять один раз (сохраняется его SHA-256).
- **WebDAV** (Nextcloud, Яндекс.Диск, ownCloud, NAS, rclone serve, Apache/nginx): HTTP и HTTPS, Basic/Digest/NTLM, докачка `Range`,
  время изменения файлов (`X-OC-Mtime`), квоты.
- **LanMirror**: поиск серверов в локальной сети (кнопка «Найти LanMirror»), подключение по WebDAV (с записью, если
  она включена в LanMirror), а если WebDAV выключен — по HTTP только для чтения; можно выбрать SFTP или FTP LanMirror.

- **Dropbox** и **OneDrive** (личные, рабочие и учебные аккаунты) через их API: вход в браузере, пароль программа
  не видит и хранит только зашифрованный токен; чтение с нужного места, большие файлы загружаются частями, время
  изменения файлов сохраняется, свободное место показывается на диске. Можно подключить не всё облако, а одну папку.

- **rclone**: любое из 70+ хранилищ rclone — Google Drive, S3, Mega, pCloud, Box, Яндекс.Диск, B2 и другие. LanDrive
  сам скачивает rclone с rclone.org (с проверкой SHA-256) и обновляет его, берёт облака из настроек rclone и для
  каждого подключения запускает `rclone serve webdav` только на этом компьютере (со случайным паролем).

**Диски**
- Каждое подключение — буква диска в Проводнике (выбранная или первая свободная), со значком и меткой; можно открыть
  Проводник сразу после подключения. Диск виден как сетевой.
- Чтение — потоком с нужного места (видео перематывается без скачивания всего файла). Запись — в локальную копию,
  которая при закрытии файла ставится в очередь фоновой загрузки: программа, сохраняющая файл, не ждёт сети.
  Очередь хранится на диске и переживает перезапуск; пока сервер недоступен, файлы ждут, а при ошибках сервера
  загрузка повторяется с растущей паузой. Если сервер так и не принял файл, копия сохраняется в папке
  «Незагруженные файлы» и показывается уведомление. На карточке подключения видно, сколько файлов ещё загружается.
  Фоновую загрузку можно выключить — тогда файл отправляется при закрытии, как раньше.
- Кэш чтения на диске (по умолчанию до 2 ГБ на подключение): файлы, прочитанные целиком или загруженные, повторно
  открываются без сети — в том числе когда сервер недоступен (вместе с последними известными списками папок).
  Копия используется, только пока на сервере тот же размер и время изменения.
- Пока сервер недоступен, можно создавать и сохранять файлы в уже открывавшихся папках и править файлы из кэша —
  всё уйдёт на сервер после подключения.
- Изменения на сервере, сделанные другими (новые, изменённые и удалённые файлы), видны в Проводнике без F5:
  недавно открытые папки перечитываются раз в 15 секунд (настраивается), а Проводнику отправляются уведомления
  WinFsp. Изменения со страницы «Файлы» тоже сразу видны на диске.
- Имена без учёта регистра, как привыкла Windows; кэш списков папок; режим «только чтение»; скрытие файлов на точку;
  служебные `desktop.ini`/`Thumbs.db` не попадают на сервер.

**Автоподключение**
- Подключение при запуске программы и запуск вместе с Windows (свёрнутой в трей).
- Пока сервер недоступен, LanDrive проверяет порт и повторяет попытки с растущей паузой; при изменении сети (Wi-Fi,
  VPN, кабель) — сразу. Оборванное соединение замечается проверкой связи и восстанавливается само.
- Буква диска остаётся, пока сервер недоступен (настраивается): обращения к ней в это время сразу завершаются ошибкой,
  а не подвешивают Проводник; после переподключения диск снова работает.
- Неверный пароль или непроверенный ключ останавливают попытки и показываются на карточке подключения.
- «Подключать только в этих сетях»: по имени сети или Wi-Fi (`HomeWiFi`, `Office*`), подсети (`192.168.1.0/24`),
  шлюзу (`gateway:192.168.1.1`), DNS-суффиксу (`dns:corp.local`) или адаптеру (`adapter:Ethernet`); `!` в начале —
  «никогда в этой сети» (например, `!adapter:*VPN*`). Кнопка «Добавить текущую сеть» заполняет правила сама. Вне этих
  сетей подключение ждёт, а уйдя из сети — отключается и снова ждёт.
- Wake-on-LAN: если при запуске программы, нажатии «Подключить» или появлении в разрешённой сети сервер не отвечает,
  LanDrive будит его (пакет во все локальные сети или на указанный адрес/роутер) и проверяет каждые несколько секунд,
  пока он загружается. Фоновые переподключения сервер не будят — он может спокойно засыпать. MAC-адрес
  определяется кнопкой «Определить», на карточке есть кнопка «Разбудить».

**Программа**
- Страница «Файлы»: обзор сервера, загрузка и скачивание файлов и папок (и перетаскиванием из Проводника), новая папка,
  переименование, удаление, отмена передачи.
- Журнал событий (подключения, обрывы, ошибки) и при желании запись в файлы по дням.
- Трей: открыть, подключить/отключить все, выход; уведомления. Одна копия программы.
- Настройки: тайм-ауты, паузы повторов, проверка связи, keep-alive, число FTP-соединений, кэш папок, фоновая загрузка,
  размер и очистка кэша чтения, поведение дисков,
  порты поиска LanMirror, автозапуск, трей, уведомления, журнал, тема, язык, обновления.
- Пароли хранятся зашифрованными (DPAPI). Обновления из GitHub Releases с проверкой SHA-256.

## Установка

На странице [Releases](https://github.com/alexsys87/LanDrive/releases) для .NET 8 и .NET 10:

| Файл | Что это |
|---|---|
| `LanDrive-netN-win-x64-setup.exe` | **рекомендуется**: ставит WinFsp (если его нет) и LanDrive |
| `LanDrive-netN-win-x64.msi` | только LanDrive (WinFsp ставится отдельно или кнопкой в программе) |
| `LanDrive-netN-win-x64-standalone.zip` | один `LanDrive.exe` без установки |
| `LanDrive-netN-win-x64.zip` | обычная сборка, нужен .NET Desktop Runtime N |

Без WinFsp программа работает (обзор файлов), а для дисков предлагает скачать WinFsp из
[официального релиза](https://github.com/winfsp/winfsp/releases) с проверкой SHA-256. WinFsp не удаляется вместе
с LanDrive: им могут пользоваться и другие программы (rclone, SSHFS-Win).

## Dropbox и OneDrive

Для входа нужно своё зарегистрированное приложение (это бесплатно): его ключ — публичный идентификатор, не секрет.
Ключ вводится в «Настройки → Облака» или встраивается в сборку переменными репозитория `DROPBOX_APP_KEY` и
`ONEDRIVE_CLIENT_ID` (Settings → Secrets and variables → Actions → Variables), тогда пользователям релиза ничего
настраивать не нужно.

**Dropbox** — [App Console](https://www.dropbox.com/developers/apps) → Create app:
1. Scoped access, Full Dropbox.
2. Permissions: `files.metadata.read`, `files.metadata.write`, `files.content.read`, `files.content.write`, `account_info.read`.
3. Settings → OAuth 2 → Redirect URIs: `http://localhost:53681/`.
4. App key — в LanDrive. Секрет приложения не нужен (PKCE).

Новое приложение Dropbox работает в режиме разработки: до 500 аккаунтов, а после 50 подключённых аккаунтов нужно
бесплатно подать заявку на рабочий режим (Production) в App Console.

**OneDrive** — [Microsoft Entra → App registrations](https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade) → New registration:
1. Supported account types: «Accounts in any organizational directory and personal Microsoft accounts».
2. Redirect URI: платформа «Public client/native (mobile & desktop)», `http://localhost:53681/`.
3. Authentication → «Allow public client flows»: Yes.
4. API permissions → Microsoft Graph → Delegated: `Files.ReadWrite`, `User.Read`, `offline_access`.
5. Application (client) ID — в LanDrive.

Подключение: «Добавить» → протокол Dropbox или OneDrive → «Войти» → вход в открывшемся браузере → «Сохранить».
Ответ браузера принимается на `http://localhost:53681/` (только этот компьютер).

## rclone

«Настройки → rclone → Скачать rclone» загружает последнюю версию с downloads.rclone.org и сверяет её с опубликованным
`SHA256SUMS`. Каждая версия лежит в своей папке (`%LOCALAPPDATA%\LanDrive\rclone\v1.xx.x`), поэтому обновление не
мешает уже открытым подключениям: новая версия используется со следующего подключения, старая удаляется, когда
освободится. Обновление проверяется не чаще раза в сутки (можно выключить). Можно указать и свой `rclone.exe`.

Облака настраиваются самим rclone: кнопка «Настроить облака (rclone config)» открывает его мастер в консоли
(n → имя → тип, например `drive`, вход в браузере). По умолчанию используется общий файл настроек rclone, тот же,
что у командной строки и Rclone UI; можно указать другой. Затем в LanDrive: «Добавить» → протокол rclone → выбрать
облако и, при желании, папку.

## Подключение к LanMirror

1. В LanMirror включите «Настройки → HTTP-сервер → WebDAV» (и «Изменение файлов через WebDAV», если нужна запись).
2. В LanDrive нажмите «Найти LanMirror» — найденные серверы показываются с именем, выберите нужный.
3. Способ подключения «Автоматически» сам выберет WebDAV или HTTP; диск появится в Проводнике.

Если сервер выключили или ноутбук ушёл из сети, LanDrive дождётся сервера и подключится снова.

## Сборка

Нужны Windows 10/11 и .NET SDK 10 (для тестов под .NET 8 — ещё .NET 8 Runtime).

```powershell
dotnet build LanDrive.sln -c Release
dotnet test tests/LanDrive.Core.Tests -c Release
dotnet test tests/LanDrive.Protocols.Tests -c Release
dotnet run --project src/LanDrive.App -f net10.0-windows
```

Структура:

| Проект | Что внутри |
|---|---|
| `src/LanDrive.Core` | модели, WebDAV, LanMirror, Dropbox и OneDrive с входом OAuth (только BCL), поиск LanMirror, логика диска (`DriveVolume`), автоподключение (`ConnectionSupervisor`) |
| `src/LanDrive.Protocols` | SFTP и SCP (SSH.NET), FTP/FTPS (FluentFTP), фабрика подключений |
| `src/LanDrive.Mount` | адаптер WinFsp, монтирование, установка WinFsp |
| `src/LanDrive.App` | WPF-интерфейс, трей, настройки |
| `third_party/winfsp-dotnet` | .NET-привязка WinFsp из исходников WinFsp |

Тесты протоколов проверяют SFTP, SCP, FTP, FTPS и WebDAV на настоящих серверах, если заданы переменные окружения
(`tests/servers/start-linux.sh` запускает OpenSSH, pyftpdlib и WsgiDAV и печатает их):

```bash
eval "$(sudo ./tests/servers/start-linux.sh | sed 's/^/export /')"
dotnet test tests/LanDrive.Protocols.Tests
```

Dropbox и OneDrive проверяются тем же набором тестов на имитациях их API (постраничные списки, `Range`, загрузка
частями, истёкший токен, ограничение частоты запросов, вход через `localhost`), а с настоящими аккаунтами — если заданы
секреты `LANDRIVE_TEST_DROPBOX` / `LANDRIVE_TEST_ONEDRIVE` в виде `<ключ приложения>:<refresh token>`.

rclone проверяется тем же набором тестов через `rclone serve webdav` с локальным хранилищем (`LANDRIVE_TEST_RCLONE` —
путь к rclone), а на Windows — монтированием через WinFsp с rclone, который программа сама скачивает.

Проверка дисков без интерфейса: `LanDrive.exe --mount-test webdav:http://127.0.0.1:8081/` (или
`ftp:host:port:user:password`, `rclone:облако|папка`) монтирует сервер, работает с файлами через обычные API Windows и пишет результат
в `%LOCALAPPDATA%\LanDrive\mount-test.log`.

### Установщики

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add --global WixToolset.UI.wixext/5.0.2
wix extension add --global WixToolset.Bal.wixext/5.0.2
wix extension add --global WixToolset.Util.wixext/5.0.2
dotnet publish src/LanDrive.App -f net10.0-windows -p:PublishProfile=win-x64-standalone -o publish/standalone
./installer/Build-Msi.ps1 -PublishDirectory publish/standalone -DotNetMajor 10 -ProductVersion 0.1.0
./installer/Build-Bundle.ps1 -MsiPath artifacts/LanDrive-net10-win-x64.msi -WinFspMsiPath winfsp-2.x.msi -DotNetMajor 10 -ProductVersion 0.1.0
```

### GitHub Actions

- `build.yml` (push в `main`, pull request): тесты протоколов на настоящих серверах (Linux); сборка под .NET 8 и 10,
  смоук-тест интерфейса, MSI с проверкой установки, setup с WinFsp: тихая установка, **монтирование WebDAV и FTP через
  WinFsp и работа с файлами на диске**, удаление.
- `release.yml` (тег `v1.2.3`): файлы релиза, `SHA256SUMS.txt`, релиз GitHub (тег с суффиксом — пред-релиз).

## Лицензии

LanDrive — MIT. Диски работают через WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos
([github.com/winfsp/winfsp](https://github.com/winfsp/winfsp)), GPLv3 с исключением FLOSS; его .NET-привязка лежит
в `third_party/winfsp-dotnet`. Также используются [SSH.NET](https://github.com/sshnet/SSH.NET) (MIT),
[FluentFTP](https://github.com/robinrodricks/FluentFTP) (MIT), [WPF-UI](https://github.com/lepoco/wpfui) (MIT).
