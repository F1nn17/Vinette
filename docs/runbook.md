# Runbook: что делать, когда что-то не так

Для дежурного. Для каждого симптома: как понять, что случилось, и что делать. Справочник настроек — [admin-guide.md](admin-guide.md), копии и откат — [backup-and-update.md](backup-and-update.md), восстановление по шагам — [backup-restore.md](backup-restore.md).

## Быстрая диагностика

1. `GET /api/v1/health/live` — процесс жив. `GET /api/v1/health/ready` — готов (Redis отвечает, каталоги данных доступны для записи). `503` без подробностей — смотрите журнал.
2. Журнал — JSON в стандартный вывод; у строки запроса есть `TraceId` (найдёте трассу в коллекторе и все строки одного запроса). Журнал аудита — `Audit:Path` или категория `Vinette.Audit`.
3. Метрики (`/metrics` с токеном): `vinette_mail_errors`, `vinette_login_refused`, доли 5xx, `vinette_scheduled_ended{outcome="failed"}`.
4. Версия: `GET /api/v1/health` → `version`.

## Симптомы

### Люди не могут войти
| Что видно | Причина | Действие |
| --- | --- | --- |
| Все получают «почта недоступна» | Vinette не достаёт до IMAP (`vinette_mail_errors{kind="unavailable"}`) | проверьте `Imap:Host/Port/Security` с машины Vinette, сертификат сервера, межсетевой экран |
| «Неверный пароль» у одного человека | пароль сменён или ошибся | это штатно; при многих попытках сработает блокировка (`auth.login` `throttled` в аудите) |
| Заблокированы все | прокси не передаёт настоящий IP | `Security:TrustedProxies` ([reverse-proxy.md](reverse-proxy.md)) |
| SSO: возврат на `/login?sso=…` | `unverified` — провайдер не подтвердил адрес; `denied` — домен не разрешён или почтовый сервер не принял токен; `failed` — ошибка у провайдера; `unavailable` — почтовый сервер | в журнале аудита `auth.sso` с `details.reason`; админ-руководство, раздел SSO |

### Все вышли после перезапуска
Сессии в памяти (`Session:Store=InMemory`) или ключи Data Protection не на постоянном томе. Для боевой установки — Redis и том для `DataProtection:KeysPath`.

### Ключи Data Protection потеряны или сертификат недоступен
Сохранённые пароли, токены и цепочки не читаются: **все войдут заново**, письма из очереди отложенной отправки попадут в «Черновики» (`session_revoked`). Данные писем не пострадали (они на почтовом сервере). Восстановите ключи и `.pfx` из копии, если она есть; если сертификат изменился, добавьте старый в `DataProtection:PreviousCertificatePaths` ([data-protection-keys.md](data-protection-keys.md)). Приложение с `RequireKeyProtection=true` не стартует без сертификата — это защита, а не поломка.

### 503 `shared_state_unavailable`
Недоступен Redis (`Shared:Store=Redis`): входы, отправка и отложенная отправка отвечают 503, а не пропускаются. Проверьте Redis и `Redis:ConnectionString`; после восстановления приложение подключается само. При Sentinel — убедитесь, что строка подключения содержит `serviceName`.

### 503 `shared_state_reset`, поды не готовы после перезапуска или замены Redis
В журнале запись уровня Critical «The security state in Redis was lost or replaced», `/api/v1/health/ready` отвечает `"reason":"shared_state_reset"`, метрика `vinette_shared_state_epoch_mismatch` равна 1. Redis пуст или это другой Redis (проверьте `Redis:ConnectionString`, `Redis:KeyPrefix`, номер базы, AOF). Верните данные или примите потерю: [disaster-recovery.md](disaster-recovery.md#1-недоступен-или-потерян-redis-storeredis). Перезапуск Vinette не помогает.

### Ответы помечены `X-Vinette-Replication: unconfirmed`, алерт `VinetteSecurityWriteUnconfirmed`
Отнятие доступа (отзыв, выход, код восстановления) записано на основном узле Redis, но реплика его не подтвердила за `Redis:SecurityWriteTimeout`. Метка `reason`: `timeout` — реплика лежит, отстаёт или отрезана (`redis-cli info replication` на основном узле); `error` — Redis не отвечает или пользователю запрещён `WAIT` (ACL); `primary_changed` — во время записи прошло переключение. Действия пользователя повторять не нужно: запись есть в журнале на томе и повторится после переключения. Без реплики вообще задайте `Redis:SecurityWriteReplicas=0`.

### Алерт `VinetteSecurityJournalFailing`
`stage=write`: не пишется `Settings:Path/security-journal` (место, права, том) — отнятия доступа не переживут переключения Redis. `stage=replay`: журнал не прочитан или запись не повторилась (повреждённый документ): смотрите журнал приложения, после переключения повторите отзывы вручную.

### Поды «не готовы» в профиле высокой доступности (Helm, `ha.enabled`)
`kubectl get pods`: `READY 0/1` у всех подов, сайт отвечает 503, перезапусков нет. Это недоступный Redis (готовность спрашивает его; проверка «жив» нет, чтобы перезапуск не усугублял): проверьте Redis и Sentinel, `Redis__ConnectionString` в Secret, сеть (`networkPolicy.extraPorts` с портами 6379 и 26379). Как только Redis ответит, поды сами станут готовы. Если не готов один под из нескольких — смотрите журнал именно этого пода и том (`/data` должен быть доступен для записи). Во время обновления или обслуживания узла `PodDisruptionBudget` не даст забрать больше `ha.podDisruptionBudget.maxUnavailable` подов сразу: `kubectl drain` будет ждать, пока остальные поды готовы. Проверка профиля целиком — `make helm-ha-check` ([helm.md](helm.md#высокая-доступность)).

### 503 «почта занята» (`Retry-After`)
Исчерпаны соединения: `Imap:MaxConnectionsPerUser` (много устройств одного ящика) или `Imap:MaxConnections`. Не поднимайте выше лимита самого почтового сервера (`mail_max_userip_connections`). При `Shared:Store=Redis` `Imap:MaxConnections` и `Imap:MaxIdleConnections` общие на все экземпляры (делить на число экземпляров не нужно); при хранилище в памяти — на каждый экземпляр отдельно. Если Redis недоступен, новые соединения не открываются (503 «занято»), открытые работают.

### Отложенные письма ушли в «Черновики»
`session_revoked`/`rejected`/`unavailable` в `Problem` письма: сервер не принял пароль или токен, был недоступен дольше `Scheduling:RetryFor`, или ключи потеряны. Письмо не потеряно: текст в «Черновиках». Для SSO-входа это бывает, если провайдер завершил вход (`invalid_grant`).

### Приложение не стартует
Сообщение называет настройку: неверное значение, каталог недоступен для записи (`DataProtection:KeysPath`, `Settings:Path`, `Attachments:Path`, `Scheduling:Path`), сертификат не читается, `RequireKeyProtection` без сертификата. Исправьте и перезапустите.

### Нет записей аудита
Проверьте `Audit:Enabled` и права на `Audit:Path`; при ошибке записи в журнале приложения будет предупреждение «The audit file could not be written» (не чаще раза в минуту), события при этом остаются в общем журнале.

### После обновления что-то не так
Откат — прежний образ; если новая версия уже записала данные в новом формате, верните копию тома ([backup-and-update.md](backup-and-update.md)). Сообщите об ошибке с версией и `correlationId` из ответа.

## Что собрать для обращения о проблеме

Версия (`/api/v1/health`), фрагмент журнала с `TraceId` или `correlationId` (**проверьте, что в нём нет адресов, которые не хотите раскрывать**), значения настроек без секретов, схема развёртывания (число экземпляров, Redis, том). Уязвимости — только приватно ([SECURITY.md](../SECURITY.md)).
