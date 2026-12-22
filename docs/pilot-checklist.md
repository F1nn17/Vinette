# Чек-лист пилота

Что сделать до того, как дать Vinette первым сотрудникам, и как проверить, что сделано. Каждый пункт — настройка, которую код не может выбрать за вас: она зависит от вашей почты и сети. Если пропустить пункт, Vinette работает, но часть защиты выключена, и при старте пишет предупреждение (его видно в журнале: `kubectl logs` или `journalctl -u vinette`).

Образец значений для Helm: [deploy/helm/values-pilot.example.yaml](../deploy/helm/values-pilot.example.yaml) (проверяется в CI вместе с чартом).

## Обязательно

| # | Что | Зачем | Как проверить |
| --- | --- | --- | --- |
| 1 | `SenderCheck:TrustedAuthservIds` (Helm `senderCheck.trustedAuthservIds`): имя сервера, который пишет `Authentication-Results` при приёме письма (в Postfix — `myhostname`) | Без него метка «отправитель подтверждён» не показывается никому, а картинки доверенных отправителей не грузятся сами | В журнале нет предупреждения `SenderCheck:TrustedAuthservIds is empty` |
| 1а | На почтовом сервере удаляется `Authentication-Results`, пришедший вместе с письмом ([mail-server.md](mail-server.md)) | Иначе злоумышленник пишет такой заголовок сам | Письмо с самодельным `Authentication-Results: <ваше имя>; dmarc=pass` не получает метку «подтверждён» |
| 2 | `AllowedHosts` (Helm `allowedHosts`): адрес сайта | Запросы с чужим `Host` отклоняются | В журнале нет предупреждения `AllowedHosts is *` |
| 3 | `Security:TrustedProxies` (Helm `security.trustedProxies`): сеть ingress, не шире | Иначе адрес клиента берётся от прокси, и блокировка входа общая для всех | Вход с двух разных адресов не блокирует друг друга; без прокси заголовку `X-Forwarded-For` не верят |
| 4 | `Imap:CaseSensitiveLogins`: `true`, если ваш IMAP различает регистр логина | Иначе ящики `Bob` и `bob` могут получить общее хранилище | Войдите как `ALICE@…` и как `alice@…`: сервер должен принять оба или ни один; настройка совпадает с его поведением |
| 5 | `DataProtection:KeysPath` на постоянном томе (образ: `/data/keys`) | Без него после перезапуска все выходят из системы, а cookie «знакомого устройства» перестаёт работать | Перезапустите под: сессии остались |
| 6 | HTTPS на входе и `Secure`-cookie | Cookie `__Host-` без HTTPS не ставится | Вход работает по `https://` |
| 7 | Версия образа закреплена (`image.tag` или `digest`), подпись проверена `scripts/verify-release.sh` | Подмена образа | Скрипт заканчивается без ошибок |

## Если реплик больше одной

- Проще всего профиль `ha.enabled: true` ([helm.md](helm.md#высокая-доступность)): он сам требует Redis для сессий, общего состояния и хранилищ (`Session__Store`, `Shared__Store`, `TwoFactor__Store`, при ключах для скриптов `AppTokens__Store`), секрет `Redis__ConnectionString` и общий том `ReadWriteMany` (ключи Data Protection, настройки, вложения). Вручную — `acceptMultipleReplicas: true` и те же значения; согласованные часы узлов ([ADR-0011](adr/0011-shared-state-redis.md)). Redis с репликой и AOF: [admin-guide.md](admin-guide.md).
- `Imap:MaxConnections` и `Imap:MaxIdleConnections` с Redis действуют на весь набор подов ([ADR-0021](adr/0021-shared-connection-count.md)).

## Желательно

- `networkPolicy.enabled`, `from` и `restrictEgress` — сетевая политика: внутрь только ingress, наружу только почта, DNS, Redis.
- `Audit:Enabled` и `Audit:Path` — журнал входов и отправок ([ADR-0020](adr/0020-audit-log.md)).
- `Session:MaxSessionsPerMailbox` — предел одновременных сессий.
- `dataProtection.requireKeyProtection` — ключи на томе шифруются сертификатом ([data-protection-keys.md](data-protection-keys.md)); обязательно при входе через организацию (`Auth__Mode=Oidc`).
- Мониторинг: `/metrics` под токеном, оповещения по 503 (`busy`) ([runbook.md](runbook.md)).
- Копия тома `/data` ([backup-and-update.md](backup-and-update.md)).

## Что проверить вручную перед запуском

1. Войти, прочитать письма, отправить, отложить, «Выйти везде» (отложенное письмо вернулось в «Черновики»).
2. Письмо из `backend/tests/fixtures/10-malicious-html.eml` (вредоносный HTML) открывается без исполнения чужого кода: `make seed` кладёт его в ящик bob стенда.
3. Неверный пароль пять раз подряд: вход блокируется, но владелец с обычного браузера не заперт чужими попытками ([threat-model.md](threat-model.md)).
4. `/metrics` без токена отвечает 401 или 404.
5. Postfix отклоняет чужого отправителя. Vinette проверяет у адреса «От» только домен, поэтому запрет писать от имени коллеги держит Postfix (`smtpd_sender_login_maps`, `reject_sender_login_mismatch`). Проверка: войдите ящиком A, в «Настройках» добавьте адрес «От» ящика B (того же домена) и отправьте письмо с этого адреса. Ожидается «Почта не разрешает писать с этого адреса» (`sender_rejected`). Если письмо ушло, Postfix не настроен ([mail-server.md](mail-server.md)).

## Второй шаг и прямой доступ

Если в пилоте включён второй шаг (`TwoFactor:Enabled`), решите, что с прямым доступом: закрыть порты 993, 587/465, 4190 и CardDAV для всех, кроме Vinette, выдать почтовым программам отдельные пароли или принять остаток ([admin-guide.md](admin-guide.md), «Чтобы второй шаг что-то значил»). Без этого один пароль всё ещё открывает почту в обход второго шага.

## Что остаётся за проверяющей стороной

Пентест развёрнутого экземпляра (прокси, TLS, заголовки, CSP в браузере) и нагрузочная проверка на вашей почте (`make load-test`, [performance.md](performance.md)). Для разбора писем в репозитории есть мутационный фаззер (`MimeParserFuzzTests`) и проверка вложенности HTML на случайной разметке (`HtmlDepthDifferentialTests`); они не заменяют фаззинг на стороне заказчика, но ловят поломки раньше.
