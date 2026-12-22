# Наблюдаемость

Что видно снаружи за работающим Vinette: метрики для Prometheus, трассы для OpenTelemetry, готовые правила оповещений и панель Grafana (VIN-288). Всё это выключено, пока вы не включите; ничего из этого не отправляется третьим лицам.

Что в телеметрию **не попадает никогда**: адреса ящиков и получателей, темы и тексты писем, имена папок, пароли, токены и cookie, полные адреса запросов и внешних серверов, имена хостов, которые выбрал пользователь (адрес вебхука, устройства push, сервера ключей). Метки и атрибуты — только фиксированные слова из списков ниже; это проверяют тесты (`ObservabilityTests`, `ExternalCallsTests`, `TracingTests`).

## Как подключить

| Что | Как |
| --- | --- |
| Метрики для Prometheus | `Metrics:Enabled=true` и `Metrics:BearerToken` (16+ символов): адрес `GET /metrics` с заголовком `Authorization: Bearer …` ([admin-guide.md](admin-guide.md), «Метрики») |
| Те же метрики в коллектор по OTLP | `Tracing:OtlpEndpoint` и `Tracing:ExportMetrics=true` |
| Трассы | `Tracing:OtlpEndpoint`, `Tracing:SampleRatio` ([admin-guide.md](admin-guide.md), «Трассировка») |
| Правила оповещений | [deploy/observability/prometheus-rules.yaml](../deploy/observability/prometheus-rules.yaml) — обычный файл правил (`promtool check rules`) |
| Панель Grafana | [deploy/observability/grafana-dashboard.json](../deploy/observability/grafana-dashboard.json) — импорт в Grafana, источник данных — Prometheus |
| Всё это в Helm | `monitoring.serviceMonitor`, `monitoring.prometheusRule`, `monitoring.grafanaDashboard` ([helm.md](helm.md)); по умолчанию выключено |

Пример для Helm с Prometheus Operator:

```bash
# Один токен, в двух Secret: тот, что читает Prometheus (vinette-metrics), и тот, что читает Vinette (vinette-secrets, ключ Metrics__BearerToken).
TOKEN="$(openssl rand -hex 24)"
kubectl create secret generic vinette-metrics --from-literal=token="$TOKEN"
kubectl create secret generic vinette-secrets --from-literal=Metrics__BearerToken="$TOKEN"
helm upgrade --install vinette deploy/helm/vinette -n mail \
  --set mail.imap.host=mail.example.com \
  --set-string config.Metrics__Enabled=true \
  --set secret.existingSecret=vinette-secrets \
  --set monitoring.serviceMonitor.enabled=true --set monitoring.serviceMonitor.tokenSecret.name=vinette-metrics \
  --set monitoring.prometheusRule.enabled=true --set monitoring.grafanaDashboard.enabled=true
```

## Метрики

Имена даны так, как их видит Prometheus. Метки только фиксированные.

| Метрика | Тип | Метки | Что считает |
| --- | --- | --- | --- |
| `vinette_mail_connections_open` | gauge | — | Открытые соединения с почтовым сервером |
| `vinette_mail_commands_queued` | gauge | — | Команды, ждущие соединения или свободного места |
| `vinette_mail_connections_opened_total` | counter | — | Открытые соединения |
| `vinette_mail_connections_closed_total` | counter | `reason` (`released`, `idle`, `lost`, `cancelled`, `shutdown`) | Закрытые соединения |
| `vinette_mail_errors_total` | counter | `kind` (`unavailable`, `revoked`, `busy`) | Неудачные обращения к почтовому серверу |
| `vinette_mail_reconnects_total` | counter | — | Повторные попытки после потери соединения |
| `vinette_mail_command_duration_seconds` | histogram | `outcome` (`ok`, `error`, `cancelled`) | Время команды IMAP без ожидания в очереди |
| `vinette_login_failures_total` | counter | — | Неверные пароли при входе |
| `vinette_login_refused_total` | counter | — | Попытки входа, отклонённые блокировкой |
| `vinette_send_limited_total` | counter | — | Письма, отклонённые лимитом отправки |
| `vinette_scheduled_ended_total` | counter | `outcome` (`sent`, `failed`), `problem` (фиксированный код) | Завершённые отложенные письма |
| `vinette_scheduled_due` | gauge | — | Отложенные письма, время которых пришло, при последнем обходе |
| `vinette_scheduled_oldest_overdue_seconds` | gauge | — | Сколько ждало самое просроченное отложенное письмо |
| `vinette_webhooks_queued` | gauge | — | Уведомления вебхуков, ожидавшие отправки или повтора в последнем раунде (взгляд этого экземпляра) |
| `vinette_webhooks_oldest_age_seconds` | gauge | — | Возраст самого старого такого уведомления |
| `vinette_webhooks_deliveries_total` | counter | `outcome` (`delivered`, `retried`, `failed`, `expired`) | Чем кончились уведомления вебхуков |
| `vinette_shared_state_epoch_mismatch` | gauge | — | 1, пока данные Redis о защите входа потеряны или подменены и вход закрыт (VIN-313); есть только при документах в Redis |
| `vinette_security_writes_unconfirmed_total` | counter | `reason` (`timeout`, `primary_changed`, `error`) | Записи, отнимающие доступ, которые реплика не подтвердила вовремя (VIN-341) |
| `vinette_security_journal_replayed_total` | counter | `op` (`token.revoke`, `session.end`, `session.account`, `factor.totp`, `factor.totp.step`, `factor.passkey`, `factor.recovery`) | Отнятия, потерянные в Redis и применённые снова из журнала |
| `vinette_security_journal_errors_total` | counter | `stage` (`write`, `replay`) | Записи журнала, которые не удалось сохранить или повторить |
| `vinette_two_factor_documents` | gauge | — | Число документов второго шага в Redis по счёту этого экземпляра, раз в минуту (`TwoFactor:Store=Redis`); у всех экземпляров одно и то же |
| `vinette_shared_state_unavailable_total` | counter | — | Обращения, которым не достался общий стор (Redis): запрос или раунд отклонён |
| `vinette_shared_state_conflicts_total` | counter | `kind` (`app-tokens`, `two-factor`, `scheduled`, `refresh-chain`) | Записи общего документа, проигравшие гонку и сделанные заново |
| `vinette_requests_refused_total` | counter | `reason` (`token_rate_limited`, `transfer_busy`, `transfer_capacity`) | Запросы, отклонённые лимитом |
| `vinette_external_call_duration_seconds` | histogram | `target`, `operation`, `outcome` | Вызовы наружу (см. ниже); `_count` — число вызовов |
| `vinette_external_call_attempts_total` | counter | `target`, `operation` | Попытки вызовов; повтор считается снова |

Метрики платформы, которые используют панель и правила: `http_server_request_duration_seconds` (запросы по `http_route` — это шаблон маршрута, не настоящий путь — и `http_response_status_code`), `http_server_active_requests`, `kestrel_active_connections`, `dotnet_process_memory_working_set_bytes`, `dotnet_process_cpu_time_seconds_total`, `dotnet_gc_pause_time_seconds_total`, `dotnet_thread_pool_queue_length`.

Метрики очередей (`vinette_webhooks_*`, `vinette_scheduled_*`) — это то, что экземпляр увидел при последнем раунде. С несколькими экземплярами берите `max`, как в правилах: каждый видит ту же очередь.

## Вызовы наружу: трассы и метрики

Каждое обращение к тому, что вне процесса, даёт один промежуток (источник `Vinette.External`) и одно измерение (`vinette_external_call_*`). Промежуток называется `external <цель> <операция>`, атрибуты:

| Атрибут / метка | Значения |
| --- | --- |
| `target` / `vinette.target` | `smtp`, `managesieve`, `dav` (календарь и контакты), `wkd`, `webpush`, `webhook`, `oidc`, `redis` |
| `operation` / `vinette.operation` | фиксированное слово: `send`, `session`, `get`/`put`/`delete`/`propfind`/`report`/…/`other` (метод HTTP из короткого списка), `fetch`, `deliver`, `refresh`, `document.read`, `document.write` |
| `outcome` / `vinette.outcome` | `ok`, `error`, `timeout`, `cancelled`, `refused` (сервер ответил отказом: отклонён получатель или пароль, ответ push-службы не 2xx, ответ вебхука не 2xx) |
| `vinette.attempts` | число попыток вызова (для запросов чтения DAV — повтор после обрыва) |

Команды IMAP остаются промежутками `mail.command` (источник `Vinette.Mail`), как раньше. Фильтр экспорта (`RequestTagsProcessor`) пропускает только перечисленные выше атрибуты: всё, что добавит библиотека позже, отбрасывается, пока его не посмотрят.

Redis: в вызовы наружу входят операции над общими документами (ключи для скриптов, второй фактор, очередь отложенных писем, цепочки обновления). Мелкие операции счётчиков и замков отдельных промежутков не дают; их отказ виден в `vinette_shared_state_unavailable_total`.

## Оповещения

[prometheus-rules.yaml](../deploy/observability/prometheus-rules.yaml): доступность (`VinetteDown`, `VinetteReplicasShort` — нужен kube-state-metrics, `VinetteHigh5xxShare`), зависимости (`VinetteMailServerUnavailable`, `VinetteSubmissionFailing`, `VinetteSlowMailCommands`, `VinetteSharedStateUnavailable`, `VinetteSharedStateReset`, `VinetteSecondStepDocumentsDropped`, `VinetteSecurityWriteUnconfirmed`, `VinetteSecurityJournalFailing`, `VinetteExternalCallsFailing`), очереди (`VinetteWebhookQueueGrowing`, `VinetteScheduledMailOverdue`, `VinetteSharedWriteConflicts`, `VinetteTransfersRefused`) и ресурсы (`VinetteMemoryHigh`).

**Пороги в правилах — стартовые, не измеренные.** Они выбраны наугад для небольшой установки (несколько десятков ящиков) и нигде не проверены на вашей нагрузке. Понаблюдайте за панелью несколько недель, затем поставьте пороги по тому, что делает ваша установка. Правило, которое срабатывает каждый день, отключают те, кого оно должно будить. Предел памяти в `VinetteMemoryHigh` — около 85 % от лимита 512 МиБ чарта; если ваш лимит другой, поменяйте число.

В чарте имя задания и Deployment в правилах заменяется именем релиза. Без чарта замените `job="vinette"` и `deployment="vinette"` на свои.

## Панель

[grafana-dashboard.json](../deploy/observability/grafana-dashboard.json): запросы (скорость по кодам, доля 5xx, время), соединения веб-сервера, отказы лимитов, почтовый сервер (соединения, время команд, ошибки, исходы), вызовы наружу (по целям, доля неудач, повторы, время), очереди (вебхуки, отложенные), общий стор (недоступность, гонки записи, вход и лимит отправки), процесс (память, процессор, пул потоков, сборка мусора). Переменные: источник данных Prometheus и `job`.

## Проверка

- `node scripts/check-observability.mjs` (входит в `make lint`): копии файлов в чарте совпадают с `deploy/observability`, панель — корректный JSON, каждая метрика `vinette_*` из правил и панели описана в этом файле.
- В CI (задание Helm, локально `make check-alerts`): `PrometheusRule` так, как его выводит чарт, проходит `promtool check rules` и `promtool test rules` ([prometheus-rules.test.yaml](../deploy/observability/prometheus-rules.test.yaml)): каждый алерт срабатывает на синтетических рядах и молчит на значениях у порога или ниже и без рядов вовсе. Новый алерт без пары проверок не пропустит `check-observability`. Тест проверяет выражения и `for`, а не то, что пороги подходят вашей установке, и не тексты сообщений; чарт с выключенными объектами их не создаёт, с включёнными — создаёт, а `serviceMonitor` без Secret с токеном отклоняется.
- Имена метрик сняты с работающего экземпляра (`GET /metrics`): гейджи подтверждены, у счётчиков и гистограмм — суффиксы `_total`, `_seconds_*` по правилам экспортёра OpenTelemetry.

## Чего здесь нет

- Измеренных порогов и нагрузки: см. [performance.md](performance.md); цифры для вашего железа нужно снять самим.
- Журналов в метриках: строки журнала связаны с трассой по `TraceId`, но сами в телеметрию не копируются.
- Отдельных промежутков для каждой операции Redis и для запросов почтового сервера по папкам и письмам.
