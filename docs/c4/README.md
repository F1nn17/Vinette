# Схемы архитектуры (C4)

Три уровня модели C4 — контекст, контейнеры, компоненты — как диаграммы Mermaid (GitHub рисует их сам; отдельных инструментов не нужно). Потоки данных (вход, чтение, отправка, уведомления, push, календарь, общее состояние) — в [flows.md](flows.md). Текстовое описание и решения — [architecture.md](../architecture.md) и [ADR](../adr/); правила границ между модулями — [ADR-0034](../adr/0034-module-boundaries.md).

Схемы составлены по коду (проекты `backend/src`, Helm-чарт `deploy/helm/vinette`) на 2026-12-22. Они упрощают: показывают, кто с кем говорит и где что хранится, а не каждый класс. Если код разошёлся со схемой, прав код: поправь схему в той же задаче.

## 1. Контекст: кто и что говорит с Vinette

```mermaid
flowchart LR
  user["Пользователь<br/>браузер или PWA"]
  script["Скрипт<br/>ключ vnt_… (Bearer)"]
  hook["Получатель уведомлений<br/>(адрес вебхука)"]
  admin["Администратор"]

  vinette["Vinette<br/>веб-клиент почты (шлюз + SPA)"]

  dovecot["Dovecot<br/>IMAP, ManageSieve"]
  postfix["Postfix<br/>SMTP submission"]
  dav["Radicale или другой<br/>CalDAV / CardDAV"]
  oidc["Провайдер входа<br/>OpenID Connect"]
  pushsvc["Службы Web Push<br/>браузеров"]
  redis[("Redis<br/>общее состояние,<br/>нужен для нескольких экземпляров")]
  mon["Prometheus, Grafana,<br/>OpenTelemetry-коллектор"]

  user -- "HTTPS: SPA, /api/v1, /hubs/mail" --> vinette
  script -- "HTTPS: /api/v1 по ключу" --> vinette
  admin -- "настройка, Helm, метрики" --> vinette
  vinette -- "IMAP / IMAPS" --> dovecot
  vinette -- "ManageSieve" --> dovecot
  vinette -- "SMTP 587 / 465" --> postfix
  vinette -- "HTTP: календарь и контакты" --> dav
  vinette -. "по желанию: вход через организацию" .-> oidc
  vinette -- "HTTPS: уведомление без отправителя и темы" --> pushsvc
  vinette -- "HTTPS, подпись HMAC" --> hook
  vinette -. "Shared:Store=Redis" .-> redis
  mon -- "/metrics, OTLP" --> vinette
```

Rspamd стоит на стороне почтового сервера, Vinette напрямую его не использует. Пароль пользователя хранится только на сервере и только зашифрованным ([ADR-0008](../adr/0008-scheduled-send.md)); письма — недоверенный контент.

## 2. Контейнеры: что запускается и где живут данные

Один процесс — приложение ASP.NET Core, которое раздаёт и SPA, и API. Масштабирование — несколько таких процессов за балансировщиком; для этого нужен Redis и общий том ([ADR-0007](../adr/0007-multiple-instances.md), [ADR-0011](../adr/0011-shared-state-redis.md), профиль `ha.enabled` в [helm.md](../helm.md)).

```mermaid
flowchart TB
  subgraph clients["Клиенты"]
    spa["SPA в браузере<br/>React, service worker только для статики,<br/>ключи PGP и S/MIME в IndexedDB"]
    api_client["Скрипты по ключу"]
  end

  lb["Ingress / балансировщик<br/>TLS, доверенные прокси"]

  subgraph vinette_pods["Vinette: 1…N одинаковых процессов (Pod)"]
    app["Vinette.Api<br/>REST /api/v1, SignalR /hubs/mail,<br/>статика SPA, /health, /metrics"]
    mail["Vinette.Mail (в том же процессе)<br/>IMAP, SMTP, ManageSieve, MIME, санитайз"]
    core["Vinette.Core (в том же процессе)<br/>модели и интерфейсы"]
    app --> mail
    app --> core
    mail --> core
  end

  vol[("Общий том /data (RWX при N > 1)<br/>ключи Data Protection, настройки,<br/>загруженные вложения, файловые хранилища")]
  redis[("Redis<br/>сессии, счётчики и замки, ключи для скриптов,<br/>2FA, очередь отложенных писем и цепочки обновления,<br/>очередь вебхуков и позиции")]

  subgraph mailsrv["Почтовый сервер администратора"]
    dovecot["Dovecot: IMAP, ManageSieve"]
    postfix["Postfix: submission"]
  end
  dav["Radicale или другой CalDAV / CardDAV"]
  oidc["OIDC-провайдер"]
  obs["Prometheus / Grafana / OTLP"]

  spa --> lb
  api_client --> lb
  lb --> app
  app -- "ключи, настройки, файлы" --> vol
  app -. "Shared:Store, Session:Store,<br/>…:Store = Redis" .-> redis
  mail --> dovecot
  mail --> postfix
  app --> dav
  app -.-> oidc
  obs --> app
```

Что где хранится ([ADR-0008](../adr/0008-scheduled-send.md), [0011](../adr/0011-shared-state-redis.md), [0030](../adr/0030-import-export-and-app-tokens.md), [0032](../adr/0032-redis-cas-for-critical-state.md), [0033](../adr/0033-webhook-delivery-queue.md), [backup-restore.md](../backup-restore.md)):

| Данные | Один экземпляр (по умолчанию) | Несколько экземпляров |
| --- | --- | --- |
| Сессии (пароль — зашифрованным) | память (`Session:Store=InMemory`) | Redis |
| Счётчики входа и отправки, замки ящика | память | Redis (`Shared:Store=Redis`) |
| Ключи для скриптов, второй фактор, очередь отложенных писем, цепочки обновления | файлы в `Settings:Path` | документы Redis с версией (`AppTokens:Store`, `TwoFactor:Store`, `Scheduling:Store`) |
| Очередь вебхуков и позиция чтения | память | Redis |
| Настройки пользователя, подписки Web Push | файлы на томе | файлы на общем томе (RWX) |
| Вложения для писем в работе | файлы на томе | общий том |
| Ключи Data Protection | файлы (`DataProtection:KeysPath`) | общий том; без них сессии не расшифровываются |
| Письма, календарь, контакты | на почтовом сервере и DAV-сервере; Vinette их не хранит | то же |

## 3. Компоненты `Vinette.Api` и его соседей

```mermaid
flowchart TB
  http["Конвейер запроса<br/>ForwardedHeaders, CSP и заголовки,<br/>SessionAuthenticationHandler (cookie или ключ vnt_),<br/>CsrfProtectionMiddleware, AppTokenScopeMiddleware,<br/>ActiveAccountMiddleware, ProblemDetails"]

  subgraph features["Vinette.Api: функции (папки)"]
    auth["Auth, Oidc, TwoFactor<br/>вход, второй шаг, смена пароля"]
    sessions["Sessions<br/>ISessionStore: память | Redis"]
    mailapi["Mail<br/>письма, папки, метки, поиск, черновики,<br/>отправка, загрузка и выгрузка"]
    sched["Scheduling<br/>отложенная отправка (файл | Redis)"]
    tokens["Tokens<br/>ключи для скриптов, вебхуки"]
    push["Push<br/>Web Push (VAPID)"]
    dav["Calendar, Contacts, Dav<br/>CalDAV и CardDAV клиент"]
    other["Settings, Filters, Pgp, Accounts,<br/>Attachments, Security, Audit"]
    hubs["Hubs<br/>SignalR /hubs/mail"]
    shared["SharedState<br/>счётчики, замки, документы Redis с версией"]
    obs["Configuration, Endpoints, Errors<br/>настройки с проверкой, health, metrics, трассы"]
  end

  corei["Vinette.Core<br/>IMailSession, IMailSessionFactory, IMailGateway,<br/>IMailSender, IMessageComposer, IMessageParser,<br/>IOutgoingMail, IMailboxWatcher, ISessionStore,<br/>IScheduledMailStore, IAppTokenStore, ITwoFactorStore,<br/>ICalendarBook, ICalCodec, SenderVerifier…"]

  subgraph mailproj["Vinette.Mail"]
    imap["ImapMailSession, MailConnectionManager<br/>пул соединений на сессию, лимиты (ConnectionPermits)"]
    watch["MailboxWatcher<br/>одно IDLE-соединение на ящик"]
    smtp["SmtpMailSender"]
    sieve["ManageSieveClient / ManageSieveFilters"]
    mime["MimeMessageParser, MimeMessageComposer,<br/>MessageHtmlSanitizer, SmimeSignatureChecker,<br/>PgpPayloadReader"]
  end

  http --> auth
  http --> mailapi
  http --> tokens
  http --> dav
  http --> other
  http --> hubs
  auth --> sessions
  mailapi --> corei
  sched --> corei
  tokens --> corei
  push --> corei
  other --> corei
  mailproj -. "реализует интерфейсы" .-> corei
  hubs --> corei
  sessions --> shared
  sched --> shared
  tokens --> shared
  auth --> shared
  features --> obs
```

Границы, которые проверяют тесты ([ADR-0034](../adr/0034-module-boundaries.md), `ModuleBoundariesTests`): `Core` ни от кого не зависит; MailKit и MimeKit только в `Vinette.Mail`; `Vinette.Api` обращается к типам `Vinette.Mail` только в перечисленных местах (регистрация, очистка соединений, хранилище разрешений на соединения, проверка второго ящика); Redis — только `SharedState` и несколько явно названных хранилищ.
