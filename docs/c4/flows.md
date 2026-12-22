# Потоки данных

Основные пути данных через Vinette, как диаграммы последовательности (Mermaid). Участники и уровни — как в [README.md](README.md); подробности и причины решений — [architecture.md](../architecture.md) и ADR. Диаграммы упрощены: проверки лимитов, аудит и метрики опущены, если они не меняют смысл потока.

## 1. Вход и сессия

Пароль проверяется входом в IMAP-сервер; Vinette не держит свою базу пользователей. Пароль хранится зашифрованным (Data Protection) и только пока живёт сессия ([ADR-0008](../adr/0008-scheduled-send.md), [architecture.md](../architecture.md), «Сессии и учётные данные»).

```mermaid
sequenceDiagram
  autonumber
  actor U as Браузер
  participant A as Vinette.Api (AuthEndpoints)
  participant L as ILoginAttempts
  participant M as Vinette.Mail (вход)
  participant D as Dovecot
  participant S as ISessionStore
  U->>A: POST /api/v1/auth/login (ящик, пароль) + CSRF
  A->>L: можно ли пробовать (адрес, пара, ящик)
  L-->>A: да / 429
  A->>M: проверить учётные данные
  M->>D: IMAP LOGIN (или XOAUTH2)
  D-->>M: OK / отказ
  M-->>A: результат
  alt у ящика включён второй фактор
    A->>S: «ожидающий вход» на 5 минут (пароль зашифрован)
    A-->>U: 200, нужен второй шаг
    U->>A: POST /auth/2fa/verify (код, код восстановления) или ключ доступа
    A->>L: те же счётчики, что и у пароля
  end
  A->>S: создать сессию (новый непрозрачный идентификатор)
  A-->>U: Set-Cookie: HttpOnly, Secure, SameSite=Strict
  Note over U,A: Дальше каждый запрос идёт с cookie: SessionAuthenticationHandler, CSRF, ActiveAccountMiddleware
```

Вход через организацию ([ADR-0012](../adr/0012-sso-oidc-xoauth2.md)): браузер уходит к провайдеру, `Oidc/` обменивает код на токены, IMAP получает токен доступа (XOAUTH2), цепочка обновления токена лежит в документе общего состояния ([ADR-0032](../adr/0032-redis-cas-for-critical-state.md)). Запрос по ключу для скриптов (`Authorization: Bearer vnt_…`) создаёт подставную сессию на один запрос ([ADR-0030](../adr/0030-import-export-and-app-tokens.md)).

## 2. Чтение письма

Письмо — недоверенный контент. Санитайз на сервере, показ только в песочнице без скриптов; внешние ресурсы заблокированы, а разрешённые картинки скачивает сервер с защитой от SSRF и встраивает в письмо ([architecture.md](../architecture.md), «Недоверенный контент»).

```mermaid
sequenceDiagram
  autonumber
  actor U as Браузер
  participant A as Vinette.Api (MessageEndpoints)
  participant C as MailConnectionManager
  participant D as Dovecot
  participant P as MimeMessageParser + MessageHtmlSanitizer
  U->>A: GET /api/v1/messages/{folder, uidValidity, uid}
  A->>C: сессия IMAP для этой веб-сессии (одно соединение, доступ по очереди)
  C->>D: FETCH тела письма
  D-->>C: сырые байты
  A->>P: разобрать MIME, выбрать части
  P-->>A: текст, очищенный HTML, вложения, проверка подписи
  A-->>U: JSON (HTML уже без скриптов, стилей и внешних ссылок)
  Note over U: ReadingPane → MessageFrame:<br/>iframe sandbox без allow-scripts и allow-same-origin
  opt пользователь разрешил картинки
    U->>A: GET /api/v1/messages/{id}?images=true
    A->>A: IExternalImageFetcher скачивает адреса картинок (до 30)<br/>только публичные адреса, имя разрешается в момент соединения, лимиты размера и времени
    A->>P: очистить тело заново с подстановкой «адрес → data URI»
    A-->>U: то же письмо, картинки встроены (что не скачалось — осталось скрытым)
  end
  opt вложение
    U->>A: GET /api/v1/messages/{id}/attachments/{partId}
    A-->>U: Content-Disposition: attachment, nosniff
  end
```

Идентификатор письма — всегда `(папка, uidValidity, uid)`; соединения у каждой веб-сессии свои и закрываются вместе с ней; слежение за «Входящими» — одно IDLE-соединение на ящик ([ADR-0006](../adr/0006-mailbox-watching.md)). События о новых письмах уходят в браузер по SignalR (`/hubs/mail`, без backplane — каждый экземпляр рассылает своим клиентам, [ADR-0007](../adr/0007-multiple-instances.md)).

## 3. Отправка: сразу и отложенная

```mermaid
sequenceDiagram
  autonumber
  actor U as Браузер
  participant A as SendEndpoints → OutgoingMailService
  participant K as MimeMessageComposer
  participant O as SmtpMailSender
  participant X as Postfix (submission)
  participant I as IMAP (Dovecot)
  U->>A: POST /api/v1/messages
  A->>K: собрать письмо (конверт отдельно, скрытые получатели только в конверте)
  K-->>A: байты письма, конверт, Message-ID
  A->>O: отправить
  O->>X: SMTP: MAIL FROM, RCPT TO …, DATA
  X-->>O: принято / отказ
  O-->>A: исход
  A->>I: положить копию в «Отправленные»
  A-->>U: 200 (копия: сохранена / нет папки / не вышло)
  Note over O,A: Обрыв после того, как приняты все получатели, — исход неизвестен:<br/>код ответа send_uncertain, автоповтора нет (не плодить дубликаты).<br/>Обрыв раньше — обычная недоступность (503).
```

Отложенная отправка ([ADR-0008](../adr/0008-scheduled-send.md), [ADR-0009](../adr/0009-scheduled-claims.md), [ADR-0010](../adr/0010-claim-fencing.md)):

```mermaid
sequenceDiagram
  autonumber
  actor U as Браузер
  participant E as ScheduleEndpoints
  participant ST as IScheduledMailStore (файл | Redis)
  participant W as ScheduledMailService (фоновая служба)
  participant CL as захват (файл | Redis)
  participant O as SmtpMailSender
  U->>E: POST /scheduled (письмо + sendAt)
  E->>E: собрать письмо сразу (ошибки видны при постановке)
  E->>ST: сохранить письмо и пароль, зашифрованный Data Protection, с ограниченным сроком
  E-->>U: 200
  loop пока не пришло время
    W->>ST: что пора отправлять
    W->>CL: взять захват (аренда, номер захвата)
    CL-->>W: держатель — только один экземпляр
    W->>O: отправить от имени ящика
    O-->>W: исход
    W->>ST: удалить или отложить повтор
  end
```

С `Scheduling:Store=Redis` описание письма — документ с версией, запись «сравнить-и-записать» ([ADR-0032](../adr/0032-redis-cas-for-critical-state.md)); файлы остаются режимом для одного экземпляра.

## 4. Уведомления для скриптов (вебхуки)

Очередь доставки, чтение «Входящих» дальше первой страницы, поколение подписки — [ADR-0033](../adr/0033-webhook-delivery-queue.md).

```mermaid
sequenceDiagram
  autonumber
  participant W as WebhookService → WebhookRunner (раз в PollInterval)
  participant T as AppTokenService (данные ключа)
  participant I as IMAP (Dovecot)
  participant Q as INotificationCursors (память | Redis, Lua)
  participant S as GuardedWebhookSender
  participant R as Получатель (https)
  loop до 8 ключей одновременно
    W->>T: ключи с включённым уведомлением
    W->>I: «Входящие» от позиции вперёд, страницами по 100
    W->>Q: EnqueueAsync: поставить в очередь и сдвинуть позицию одним шагом
    W->>Q: ClaimAsync: взять уведомления, которым пришёл срок (аренда)
    W->>S: вызвать адрес
    S->>R: POST, подпись HMAC, X-Vinette-Attempt, тот же delivery при повторах
    alt 2xx
      W->>Q: CompleteAsync
    else неудача
      W->>Q: RetryAsync (пауза растёт) или GiveUpAsync после MaxAttempts
    end
  end
```

Только `https`, только общедоступные адреса (`GuardedConnect`), без переходов и cookie; в уведомлении нет темы и отправителя, если их не просили.

## 5. Web Push

Уведомление браузеру, пока живёт сессия ([ADR-0031](../adr/0031-web-push.md)).

```mermaid
sequenceDiagram
  autonumber
  actor U as Браузер
  participant H as MailHub / MailHubConnections
  participant PW as PushWatchService
  participant MW as IMailboxWatcher (IDLE)
  participant PS as PushSender
  participant B as Служба push браузера
  U->>H: подключение к /hubs/mail
  H->>PW: EnsureAsync (есть подписки?)
  PW->>MW: слушатель «Входящих» с данными сессии
  MW-->>PW: пришло новое письмо
  PW->>PS: отправить (VAPID, шифрование RFC 8291)
  PS->>B: HTTPS (без отправителя и темы)
  B-->>U: уведомление в системе → service worker
```

Пароль для слежения берётся из сессии и нигде не хранится; когда сессия кончилась, push прекращается.

## 6. Календарь и контакты

```mermaid
sequenceDiagram
  autonumber
  actor U as Браузер
  participant CE as CalendarEndpoints / ContactEndpoints
  participant DC as DavClient (DavHttpHandler)
  participant DV as DAV-сервер (Radicale)
  U->>CE: /api/v1/calendar/events (или контакты)
  CE->>DC: запрос от имени ящика (логин и пароль сессии)
  DC->>DV: PROPFIND / REPORT / PUT с If-Match (ETag) / DELETE
  Note over DC,DV: только тот же узел, без переходов, новое соединение на запрос (VIN-271), ответ без DTD
  DV-->>DC: XML / iCalendar / vCard
  DC-->>CE: события и контакты (ICalCodec, VCardCodec — свой разбор)
  CE-->>U: JSON
```

Vinette события и контакты не хранит ([ADR-0023](../adr/0023-contacts-carddav.md), [ADR-0026](../adr/0026-calendar-caldav.md)). Окно календаря раскрывает повторения под общим бюджетом шагов на запрос.

## 7. Общее состояние при нескольких экземплярах

```mermaid
flowchart LR
  subgraph pods["N процессов Vinette"]
    p1["Процесс 1"]
    p2["Процесс 2"]
  end
  redis[("Redis")]
  vol[("Общий том /data")]
  p1 & p2 -- "сессии, счётчики входа и отправки,<br/>замок на ящик, лимит соединений" --> redis
  p1 & p2 -- "документы с версией (сравнить-и-записать, Lua):<br/>ключи для скриптов, 2FA, отложенные письма,<br/>цепочки обновления" --> redis
  p1 & p2 -- "очередь вебхуков и позиции" --> redis
  p1 & p2 -- "ключи Data Protection, настройки,<br/>подписки Web Push, вложения" --> vol
```

Что делает Redis ([ADR-0011](../adr/0011-shared-state-redis.md), [ADR-0032](../adr/0032-redis-cas-for-critical-state.md), [ADR-0033](../adr/0033-webhook-delivery-queue.md)): считает общие пределы, хранит документы так, что из двух писателей одной ревизии записывает один, и держит очередь доставки. Отказ Redis закрывает пределы (ответ 503, не «пускать всех») и делает процессы «не готовыми» (`/health/ready`), не перезапуская их. Redis без постоянного хранения и репликации теряет состояние при перезапуске; что при этом может случиться — в [ADR-0032](../adr/0032-redis-cas-for-critical-state.md) и [admin-guide.md](../admin-guide.md). Профиль Helm `ha.enabled` проверяет всё, что для этого нужно, при установке ([helm.md](../helm.md)).
