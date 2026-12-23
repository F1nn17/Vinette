# Установка в Kubernetes (Helm)

Helm-чарт [deploy/helm/vinette](../deploy/helm/vinette) ставит Vinette в режиме «только UI» (VIN-125): само приложение, а почтовый сервер (Dovecot и Postfix) у вас уже есть и работает отдельно ([mail-server.md](mail-server.md)). Чарт создаёт Deployment, Service, при желании Ingress, ConfigMap с настройками, Secret и том для ключей.

Нужны Kubernetes 1.27 и новее и Helm 3 или 4. Образ — `ghcr.io/f1nn17/vinette`, по умолчанию тег совпадает с версией чарта.

## Быстрый старт

```bash
helm install vinette deploy/helm/vinette --namespace mail --create-namespace \
  --set mail.imap.host=mail.example.com \
  --set ingress.enabled=true --set ingress.className=nginx \
  --set 'ingress.hosts[0].host=mail.example.com' --set 'ingress.hosts[0].paths[0].path=/' \
  --set 'ingress.tls[0].secretName=vinette-tls' --set 'ingress.tls[0].hosts[0]=mail.example.com' \
  --set 'security.trustedProxies[0]=10.244.0.0/16'
helm test vinette --namespace mail     # спрашивает адрес проверки у сервиса
```

Удобнее собственный файл значений:

```yaml
# my-values.yaml
mail:
  imap: { host: mail.example.com, port: 993, security: Tls }
  smtp: { port: 587, security: StartTls }       # host пуст: тот же, что у IMAP
branding:
  name: Acme Mail
  accent: "#1F6FEB"
security:
  trustedProxies: ["10.244.0.0/16"]             # где работает ваш ingress-контроллер
ingress:
  enabled: true
  className: nginx
  hosts:
    - host: mail.example.com
      paths: [{ path: /, pathType: Prefix }]
  tls:
    - secretName: vinette-tls
      hosts: [mail.example.com]
persistence:
  size: 1Gi
```

```bash
helm install vinette deploy/helm/vinette -n mail --create-namespace -f my-values.yaml
```

Кроме `mail.imap.host` обязательного нет. Значения проверяет схема ([values.schema.json](../deploy/helm/vinette/values.schema.json)): пустой адрес, неверный режим защиты соединения или порт вне 1–65535 отклоняются при установке, а не при первом входе.

## Что обязательно сделать

- **HTTPS перед приложением.** Cookie сессии `Secure`: без HTTPS (кроме `localhost`) войти нельзя. Обычно TLS заканчивается на ingress ([reverse-proxy.md](reverse-proxy.md), там же про WebSocket для обновлений в реальном времени: для ingress-nginx дополнительных настроек не нужно).
- **`security.trustedProxies`.** Адреса, откуда ingress-контроллер ходит к поду, в виде CIDR (диапазон подов контроллера). Без этого приложение видит адрес контроллера вместо адреса человека: ограничение входов считает всех одним, а в журнале нет настоящих адресов. Если включён `ingress.enabled`, пустой список — ошибка установки (VIN-151): без него ограничение входов видело бы один адрес контроллера на всех, и один недоброжелатель блокировал бы вход всем. Указывайте не весь диапазон подов кластера, а только поды контроллера (`/32` или не шире `/24`): каждый под из списка может подставить любой адрес клиента в `X-Forwarded-For`. Шире `/24` для IPv4 — предупреждение после установки. Закройте доступ остальным подам включив `networkPolicy.enabled` (ниже).
- **`senderCheck.trustedAuthservIds`.** Имена, которыми ваш почтовый сервер начинает заголовок `Authentication-Results` (`myhostname` в Postfix). **Пока список пуст, ни одно письмо не получает отметки «подтверждён»**, и после установки выводится предупреждение; имя сервера не подставляется само ([mail-server.md](mail-server.md#проверка-отправителей-rspamd)).
- **`allowedHosts`.** Имена, под которыми сайт открывается (`vinette.example.com`); запросы с другим заголовком `Host` отклоняются. Пусто — любое имя (`*`), и при запуске в журнале предупреждение: подставленный заголовок `Host` попадает в кеши и ссылки, поэтому в боевой установке имя лучше назвать.
- **Постоянный том.** Ключи Data Protection лежат на томе `/data`: без них все выходят из системы при каждом перезапуске и пропадают отложенные письма. Том включён по умолчанию (`persistence.enabled: true`, 1 ГиБ). `helm uninstall` **не удаляет** созданный чартом том: ключи нужны, чтобы вернуться. Удалите его сами, когда уверены (`kubectl delete pvc`).

## Настройки

| Ключ значений | Что делает | По умолчанию |
| --- | --- | --- |
| `image.repository`, `image.tag`, `image.digest`, `image.pullPolicy` | Образ. Пустой тег — версия чарта. `digest` (`sha256:…`) главнее тега ([image-security.md](image-security.md)) | `ghcr.io/f1nn17/vinette` |
| `mail.imap.*`, `mail.smtp.*` | Почтовый сервер: `host`, `port`, `security` (`Tls`, `StartTls`, `None`), `allowInvalidCertificate` (только для проверок), `skipCertificateRevocationCheck` (свой удостоверяющий центр без CRL/OCSP; отозванный сертификат будет принят) | IMAP 993 `Tls`, SMTP 587 `StartTls` |
| `branding.*` | Название, акцент, подпись, «Powered by» ([white-label.md](white-label.md)); логотип и значок на этом чарте пока не подключаются (нужен файл в поде) | |
| `security.trustedProxies`, `security.trustedOrigins` | Доверенные прокси (CIDR) и адреса сайта, если прокси не передаёт `Host` | пусто |
| `networkPolicy.*` | `enabled`, `from` (кто может подключаться: пространство имён и поды ingress-контроллера, формат NetworkPolicy), `restrictEgress` (ещё и ограничить исходящее: DNS, порты IMAP и SMTP, `revocationPorts` — по умолчанию 80, [проверка отзыва сертификата](#исходящее-и-отзыв-сертификата), — и `extraPorts`; всё прочее нужно перечислить: 6379 для Redis, 443 для провайдера входа, **4190 для фильтров (ManageSieve, `Filters:Enabled`)**, порт CardDAV (`Contacts:Enabled`, обычно 443 или 5232) и порт службы смены пароля (`PasswordChange:Enabled`, обычно 443); не перечисленные порты закрыты, и функция молча не заработает). Без политики любой под кластера может обратиться к Vinette напрямую и подделать адрес клиента, если входит в `trustedProxies`. Нужен сетевой плагин, который исполняет политики. Если включить без `from`, установка не пройдёт (VIN-159) | выключено |
| `replicaCount`, `acceptMultipleReplicas` | Ключи для скриптов (`config: {AppTokens__Enabled: "true"}`) с числом подов больше 1 или с `config: {Shared__Store: Redis}` — ошибка установки, `acceptMultipleReplicas` её не снимает (VIN-275, ADR-0030); её снимает только `config: {AppTokens__Store: Redis, Shared__Store: Redis}` (VIN-276, ADR-0032; нужен `Redis__ConnectionString`, у Redis — AOF и реплика). `AppTokens__Store: Redis` без `Shared__Store: Redis` — тоже ошибка. Больше одного пода без `acceptMultipleReplicas: true` — ошибка установки (VIN-156): нужны Redis для сессий, общий том `ReadWriteMany` с атомарным «создать новый» (POSIX, NFS) и согласованные часы узлов, а настройки и лимиты отправки и входа общие для подов только при `config: {Shared__Store: Redis}` и подключении к Redis (секрет `Redis__ConnectionString`; [ADR-0011](adr/0011-shared-state-redis.md)), иначе остаются на каждом поде отдельно. Очередь отложенных писем безопасна: письмо захватывается на время аренды ([ADR-0009](adr/0009-scheduled-claims.md)), поэтому отправлять могут все поды. С `config: {Scheduling__Store: Redis}` (VIN-285, [ADR-0032](adr/0032-redis-cas-for-critical-state.md)) очередь и цепочки обновления лежат в Redis: общий том и согласованные часы им не нужны (том остаётся для ключей Data Protection, настроек и вложений); значение, кроме `File` и `Redis`, — ошибка установки. Читайте также [ADR-0007](adr/0007-multiple-instances.md) | 1, `false` |
| `monitoring.serviceMonitor.*`, `monitoring.prometheusRule.*`, `monitoring.grafanaDashboard.*` | Необязательные объекты мониторинга (VIN-288): ServiceMonitor (нужен Secret с токеном метрик: `tokenSecret.name`), PrometheusRule с правилами оповещений и ConfigMap с панелью Grafana. Пороги правил — стартовые, не измеренные ([observability.md](observability.md)). Само приложение отдаёт метрики, только если задать `config: {Metrics__Enabled: "true"}` и токен | всё выключено |
| `config` | Любая другая настройка по имени с `__` вместо двоеточия: `Session__IdleTimeout: "04:00:00"` ([admin-guide.md](admin-guide.md)) | пусто |
| `ha.*` | **Профиль высокой доступности** (VIN-287, раздел «Высокая доступность» ниже): `enabled` (включает его), `replicas` (подов, не меньше 2; по умолчанию 2), `acceptReadWriteOnce` (том `ReadWriteOnce`, но все поды на одном узле: пробный запуск), `minReadySeconds`, `podDisruptionBudget.maxUnavailable` (сколько подов может забрать плановое обслуживание узла; 1), `spread.zones` (разносить поды ещё и по зонам), `preStopSleepSeconds` (пауза перед закрытием соединений, чтобы сервис успел перестать слать запросы; 10, нужен Kubernetes 1.30+), `terminationGracePeriodSeconds` (60), `autoscaling.*` (необязательное автомасштабирование по процессору; нужен metrics server). Включённый профиль заменяет `replicaCount` и `acceptMultipleReplicas`; чарт не установится без Redis для сессий и общего состояния, без хранилищ второго шага входа и ключей для скриптов в Redis и без тома, в который пишут все поды | выключено |
| `secret.existingSecret`, `secret.values` | Секретные настройки (строка соединения с Redis, токен метрик): свой Secret, ключи которого называются как переменные (`VINETTE_Redis__ConnectionString`), или значения в чарте. Лучше свой Secret: значения из `values` хранятся в истории релиза | пусто |
| `dataProtection.requireKeyProtection` | `false`; `true` — чарт не ставится без `dataProtection.certificate.existingSecret`, приложение не запускается с открытыми ключами. Включайте при `config.Auth__Mode=Oidc` |
| `dataProtection.certificate.existingSecret` | Secret с `keys.pfx` и `password`: ключи на томе шифруются сертификатом ([data-protection-keys.md](data-protection-keys.md)) | пусто |
| `persistence.*` | `enabled`, `existingClaim`, `storageClass`, `size`, `accessModes` | включён, 1 ГиБ |
| `service.*`, `ingress.*` | Service (80 → 8080) и Ingress | ClusterIP, Ingress выключен |
| `resources`, `nodeSelector`, `tolerations`, `affinity` и т. п. | Обычные настройки пода | запрос 50m, 128 МиБ; предел 512 МиБ |
| `podSecurityContext`, `securityContext` | Не root (1654), файловая система только для чтения, без привилегий Linux, профиль seccomp `RuntimeDefault` ([image-security.md](image-security.md)) | включено |

Secret с сертификатом ключей:

```bash
kubectl -n mail create secret generic vinette-keys \
  --from-file=keys.pfx=./keys.pfx --from-file=password=./password.txt
helm upgrade vinette deploy/helm/vinette -n mail --reuse-values --set dataProtection.certificate.existingSecret=vinette-keys
```

## Исходящее и отзыв сертификата

Vinette проверяет, не отозван ли сертификат почтового сервера (IMAP, отправка, фильтры). Для этого под скачивает список отзыва (CRL) или спрашивает OCSP по адресам, записанным в самом сертификате, — почти всегда это `http://`, порт 80; тем же путём может докачиваться промежуточный сертификат. С `networkPolicy.restrictEgress` эти порты открывает `networkPolicy.revocationPorts` (по умолчанию `[80]`). Если порт закрыт, сертификат проверить нельзя: вход отвечает 503, а в журнале — `unable to get certificate CRL` (VIN-357).

- Порт открыт **на любые адреса**: в сетевой политике нельзя назвать узел по имени, а адреса списков у центров меняются. Если это важно и адреса постоянны, оставьте `revocationPorts: []` и добавьте своей сетевой политикой правило с `ipBlock` (политики складываются).
- Список на другом порту — назовите его: `networkPolicy.revocationPorts: [8080]`. Порт берётся тот, на котором слушает получатель (для службы в кластере — порт пода, а не Service).
- `revocationPorts: []` годится для своего удостоверяющего центра, который не публикует ни CRL, ни OCSP, — вместе с `mail.imap.skipCertificateRevocationCheck`, `mail.smtp.skipCertificateRevocationCheck` и, с фильтрами, `config.Filters__SkipCertificateRevocationCheck` ([admin-guide.md](admin-guide.md)). Если список пуст, а проверка где-то осталась, чарт предупредит после установки.

## Высокая доступность

Профиль `ha.enabled: true` (VIN-287) ставит несколько подов за одним сервисом так, чтобы обновление, потеря пода и плановое обслуживание узла не прерывали работу сайта. Полный пример значений — [deploy/helm/values-ha.example.yaml](../deploy/helm/values-ha.example.yaml) (проверяется в CI вместе с чартом).

**Что нужно принести с собой** (чарт этого не ставит):

- **Redis**, потерявший данные, закрывает вход и переводит поды в «не готов», пока администратор не решит ([disaster-recovery.md](disaster-recovery.md#1-недоступен-или-потерян-redis-storeredis), VIN-313).
- **Redis** с репликой и Sentinel либо управляемый сервис, с включённым AOF, паролем и TLS: [admin-guide.md](admin-guide.md) и [ADR-0032](adr/0032-redis-cas-for-critical-state.md). Один Redis — единая точка отказа: пока его нет, поды сообщают «не готов» и сайт отвечает 503. Строку подключения кладите в свой Secret (`secret.existingSecret`, ключ `VINETTE_Redis__ConnectionString`).
- **Том, в который пишут все поды** (`ReadWriteMany`: NFS, CephFS, файловая служба облака; SMB не годится — нет атомарного «создать новый»). На нём остаются ключи Data Protection, настройки и вложения. Если том `ReadWriteOnce`, а все поды работают на одном узле (kind, пробный запуск), включите `ha.acceptReadWriteOnce`; на нескольких узлах такой том оставит часть подов ждать.

**Что чарт требует** (иначе `helm install` останавливается и называет ключ): `config.Session__Store: Redis` и `config.Shared__Store: Redis`; Redis-подключение; `config.TwoFactor__Store: Redis`, если второй шаг входа включён (а он включён по умолчанию); `config.AppTokens__Store: Redis` вместе с `AppTokens__Enabled`; постоянный том. Очередь отложенных писем лучше тоже в Redis (`config.Scheduling__Store: Redis`): тогда ей не нужны ни общий том, ни согласованные часы; без этого чарт при установке напоминает об этом.

**Что делает профиль:**

| Что | Как |
| --- | --- |
| Обновление | `RollingUpdate`, `maxUnavailable: 0`, `maxSurge: 1`: новый под должен стать готовым (и продержаться `minReadySeconds`), прежде чем остановят старый |
| Плановое обслуживание узла | `PodDisruptionBudget` (`maxUnavailable: 1`) |
| Размещение | `topologySpreadConstraints` по узлам и (по умолчанию) по зонам, мягкие (`ScheduleAnyway`): кластер из одного узла тоже работает. Свои `topologySpreadConstraints` в значениях заменяют эти |
| Остановка пода | пауза `preStop` (10 с), чтобы сервис перестал слать запросы, затем до 60 с на закрытие соединений (приложение ждёт до 30 с) |
| Готовность | каждые 5 с: Redis отвечает и в каталоги данных можно писать. Пока Redis недоступен, поды уходят из балансировки, но **не перезапускаются** (проверка «жив» на Redis не смотрит: перезапуск ему не поможет) |
| Автомасштабирование | необязательно (`ha.autoscaling.enabled`); соединения долгие, поэтому уменьшение — не чаще одного пода за 5 минут после 15 минут покоя |

Живые обновления идут по WebSocket без липкой маршрутизации ([ADR-0007](adr/0007-multiple-instances.md)): ingress должен пропускать `Upgrade` и держать соединение дольше минуты (в примере — аннотации для nginx). Пределы соединений с почтовым сервером (`Imap:MaxConnections`) при `Shared__Store: Redis` общие на все поды.

**Как проверено.** `scripts/helm-ha-check.sh` (в CI, задание «Helm chart», шаг «High availability in kind»; можно и руками) ставит профиль с двумя подами и Redis в kind и 150 секунд спрашивает сервис пятью запросами в секунду из пода внутри кластера. За это время: обновление подов и удаление одного пода, оба без единого неудачного запроса; затем Redis останавливают — оба пода становятся «не готовы» и не перезапускаются, — и возвращают — поды снова готовы. Отказ основного узла Redis (Sentinel) и перенос тома между узлами в CI не проверяются.

## Устройство

- **Один экземпляр** (без профиля высокой доступности). `replicaCount: 1`, стратегия обновления `Recreate`: данные пишет один под, сессии хранятся в его памяти. Старый под останавливается до запуска нового, поэтому при обновлении есть пауза в несколько секунд и пользователи входят заново, если не включён общий том и Redis. Несколько экземпляров нужны только при общем `ReadWriteMany`-томе и `Session__Store=Redis` ([admin-guide.md](admin-guide.md), [ADR-0007](adr/0007-multiple-instances.md)); при `replicaCount` выше 1 чарт предупреждает.
- **Корневая файловая система только для чтения.** Приложение пишет только в `/data` (ключи, настройки, вложения, отложенные письма, временные файлы). Каталоги внутри тома оно создаёт само при запуске, а если не может — не стартует и называет настройку.
- **Проверки состояния** (VIN-163): запуск и жизнь — `/api/v1/health/live` (процесс работает; перезапуск ему не поможет, если упал Redis или том, поэтому они сюда не входят); готовность — `/api/v1/health/ready` (отвечает Redis, когда он используется, и в каталоги данных можно писать; иначе 503, и под выходит из балансировки). `helm test` по-прежнему спрашивает `/api/v1/health`.
- **Изменение настроек перезапускает под** (контрольная сумма ConfigMap и Secret в аннотациях): приложение читает настройки при запуске.
- Токен сервисной учётной записи не монтируется: Vinette не обращается к API Kubernetes.

## Обновление

```bash
helm upgrade vinette deploy/helm/vinette -n mail --reset-then-reuse-values --set image.tag=0.1.1
```

Перед обновлением снимите копию тома и прочитайте [backup-and-update.md](backup-and-update.md) (совместимость версий, откат: `helm rollback`). Обновляйте чарт и образ вместе: версия чарта совпадает с версией продукта (это проверяет `make check-version`).

## Как проверено

- `helm lint --strict` и схема значений: пустой адрес сервера и неверный режим отклоняются.
- Отзыв сертификата за сетевой политикой (CI, `scripts/helm-revocation-check.sh`): в kind с `restrictEgress` и почтовым сервером, сертификат которого называет список отзыва на порту 80, вход отвечает 503 без порта и 200 с портом по умолчанию; сценарий сначала убеждается, что кластер исполняет политики. OCSP и проверка фильтров в этом сценарии не участвуют.
- Установка в kind (CI, задание «Helm chart», и вручную на Kubernetes 1.37): под доходит до готовности, `helm test` проходит; сквозные тесты Playwright (вход, чтение, отправка, черновики, метки, настройки, политика безопасности) проходят против пода с настоящей почтой на Dovecot; в журнале нет ошибок; проверены шифрование ключей сертификатом из Secret и перезапуск пода (`rollout restart`).
- При проверке нашлась и исправлена ошибка: на пустом томе (каждый новый PVC) не было каталога временных файлов, и первый вход падал. Теперь приложение создаёт его при запуске.

## Чего здесь нет

- Чарт не публикуется в реестре (нет `helm repo` и OCI): ставьте из каталога репозитория соответствующего тега. Публикация чарта вместе с релизом — отдельная задача, если она понадобится.
- Автомасштабирование и `PodDisruptionBudget` есть только в профиле высокой доступности: при одном экземпляре они мало что дают.
- Нет собственного почтового сервера и Redis: чарт ставит только Vinette. Redis для высокой доступности — управляемый или с Sentinel — ваш; манифест `deploy/helm/ci/redis.yaml` из одного пода без пароля нужен только CI.
