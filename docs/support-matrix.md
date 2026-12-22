# Матрица поддержки

Что с чем Vinette работает и **что из этого действительно проверяется**. Три слова в таблицах означают разное:

- **Проверяется** — это гоняет CI на каждом PR (или по расписанию, если сказано) либо тест лежит в репозитории и запускается `make test`/`make test-integration`.
- **Проверено вручную** — прогонялось людьми при выпуске или аудите, CI этого не повторяет. Такая строка может устареть: у неё указан источник.
- **Не проверялось** — должно работать по спецификации протокола или документации, но подтверждения у проекта нет. Нашли расхождение — заведите issue.

Политика выпусков и сроки исправлений — [support-policy.md](support-policy.md). Эта страница — про то, **на чём** работает продукт. Числа версий взяты из файлов репозитория; если файл изменился, а страница нет, `make check-docs` этого не заметит, поэтому у каждой строки указан файл-источник.

## Почтовый сервер

| Что | Статус | Источник |
| --- | --- | --- |
| Dovecot + Postfix в `docker-mailserver` 16.0.1 — интеграционные тесты (`make test-integration`) | Проверяется | `backend/tests/Vinette.TestSupport/DovecotFixture.cs` |
| Dovecot 2.4 + Postfix в `docker-mailserver` 17.0.0 — dev-почта, e2e (`make dev-mail`, `make e2e`) | Проверяется | `deploy/docker/compose.dovecot.yaml`, [AGENTS.md](../AGENTS.md) |
| Dovecot 2.3 | Не проверялось (версия Dovecot внутри образа 16.0.1 в документах проекта не фиксируется — смотрите сам образ) | — |
| GreenMail 2.1.18 — только dev и часть тестов; не умеет `SPECIAL-USE`, `QRESYNC`: на нём проверяются запасные пути | Проверяется, **не для боевой работы** | `deploy/docker/compose.dev.yaml` |
| Cyrus, Courier, Exchange, Gmail по IMAP | Не проверялось | [mail-server.md](mail-server.md), «Что проверено» |
| Rspamd: Vinette читает его заголовки (`Authentication-Results`), сам с ним не разговаривает | Не проверялось в CI (заголовки проверяются на готовых фикстурах писем) | [mail-server.md](mail-server.md) |

### Расширения IMAP

Обязательные и необязательные расширения, и что без них происходит, — в таблице [mail-server.md](mail-server.md) («Что нужно от почтового сервера»). Коротко: обязательны вход, TLS (993 или STARTTLS), UID, ключевые слова-метки (`PERMANENTFLAGS \*`), поиск с UTF-8 и `APPEND`; необязательны `IDLE`, `CONDSTORE`, `QRESYNC`, `MOVE`, `SPECIAL-USE`, `QUOTA`, `ID`, `PREVIEW`; `ACL` нужен только для общих папок ([ADR-0028](adr/0028-shared-mailboxes-and-accounts.md)). `METADATA` Vinette не использует. Проверить свой сервер: `make dev-mail-check` для dev-почты или скрипт из [mail-server.md](mail-server.md). Без `QRESYNC` и `SPECIAL-USE` работают запасные пути — они проверяются на GreenMail.

## Контакты и календарь

| Что | Статус | Источник |
| --- | --- | --- |
| Radicale `tomsquest/docker-radicale:386.3.0.6.3`: CardDAV (контакты) и CalDAV (календарь), e2e `contacts.spec.ts`, `calendar.spec.ts`, `invitations.spec.ts` | Проверяется | `deploy/docker/compose.dovecot.yaml`, [ADR-0023](adr/0023-contacts-carddav.md), [ADR-0026](adr/0026-calendar-caldav.md) |
| Другие CardDAV/CalDAV-серверы (Nextcloud, Baïkal, SOGo, iCloud, Google) | Не проверялось | — |
| Включено только настройками: `Contacts:Enabled`, `Calendar:Enabled` (по умолчанию выключено) | — | [admin-guide.md](admin-guide.md) |

## Вход через организацию (OIDC)

| Что | Статус | Источник |
| --- | --- | --- |
| Поток Authorization Code с PKCE против **тестового провайдера** (`FakeIdentityProvider`) | Проверяется | `backend/tests/Vinette.Api.Tests/OidcSignInTests.cs` |
| Keycloak, Entra ID и другие настоящие провайдеры | Не проверялось: в документах они названы как примеры, настройка — [admin-guide.md](admin-guide.md), «Вход через организацию (SSO)» |
| Токен провайдера принимает Dovecot (`OAUTHBEARER`/`XOAUTH2`) | Не проверялось в CI | [ADR-0012](adr/0012-sso-oidc-xoauth2.md) |

## Redis

| Что | Статус | Источник |
| --- | --- | --- |
| Redis 7.2 (`redis:7.2-alpine`) — интеграционные тесты общего состояния, Lua-скрипты (ключи для скриптов, второй шаг, очередь отложенных, вебхуки) | Проверяется | `backend/tests/Vinette.TestSupport/RedisFixture.cs` |
| Redis 8.12.2 — установка HA-профиля в kind | Проверяется | `deploy/helm/ci/redis.yaml` |
| Redis с Sentinel: переключение на реплику | Проверяется (`RedisFailoverTests`, `RedisSentinelCluster`) | `backend/tests/Vinette.Api.Tests/RedisFailoverTests.cs` |
| Redis 6, Valkey, Redis Cluster | Не проверялось | — |
| Постоянство: AOF и реплика нужны, чтобы отзыв ключа или потраченный код восстановления не вернулись при потере основного узла; репликация асинхронна | Требование к вам; отказ основного узла в тестах хранилищ не воспроизводится | [ADR-0032](adr/0032-redis-cas-for-critical-state.md), [admin-guide.md](admin-guide.md) |

## Kubernetes и Helm

| Что | Статус | Источник |
| --- | --- | --- |
| Чарт требует Kubernetes `>=1.27.0-0` | Заявлено в чарте, нижняя граница сама **не проверяется** | `deploy/helm/vinette/Chart.yaml` |
| `helm lint --strict`, `helm template` (матрица отказов) и установка в **kind** (в том числе HA-профиль с двумя подами и Redis) | Проверяется (задание «Helm chart») | `.github/workflows/ci.yml`, `scripts/helm-ha-check.sh` |
| HA-профиль на k3d (Kubernetes 1.35.5): обновление без потерянных запросов, отказ и возврат Redis | Проверено вручную при VIN-287 | [helm.md](helm.md), [ROADMAP.md](../ROADMAP.md) |
| Обновление с `v0.2.0` на ветку, откат | Проверяется по PR, меняющим `deploy/`, и раз в неделю; **необязательное задание** | `.github/workflows/upgrade-test.yml`, [upgrade.md](upgrade.md) |
| Путь обновления с 0.1.x, несколько узлов и зон, перенос тома `ReadWriteMany` между узлами, управляемые Kubernetes облаков (EKS, GKE, AKS) | Не проверялось | [upgrade.md](upgrade.md), [helm.md](helm.md) |

## Образ и платформы

| Что | Статус | Источник |
| --- | --- | --- |
| Образ `linux/amd64` и `linux/arm64`, без root, файловая система только для чтения | Собирается в CI и релизе; **запускается и проверяется только amd64** (e2e, Helm, Trivy) | `.github/workflows/ci.yml`, `release.yml` |
| Основа: `mcr.microsoft.com/dotnet/aspnet:11.0` (chiseled), сборка на `dotnet/sdk:11.0` и `node:24` | Проверяется | `deploy/docker/Dockerfile` |
| Сканирование уязвимостей (Trivy), SBOM, подпись | Проверяется на каждом PR и выпуске | [image-security.md](image-security.md) |
| Голое железо: Linux x64 или arm64 с systemd | arm64 не проверялось | [install-bare-metal.md](install-bare-metal.md) |
| Windows и macOS как среда запуска | Не поддерживаются (разработка — да, см. [README](../README.md)) | — |

## Браузеры

| Что | Статус | Источник |
| --- | --- | --- |
| Chromium (Playwright, «Desktop Chrome») — все сквозные сценарии, axe-core по ключевым экранам и по экранам, появившимся позже ([a11y-screens.spec.ts](../frontend/e2e/a11y-screens.spec.ts)) | Проверяется | `frontend/playwright.config.ts`, [accessibility.md](accessibility.md) |
| Firefox (Playwright, «Desktop Firefox») — ключевые сценарии: вход и выход, чтение письма, написание и отправка, настройки, календарь (`auth`, `reading`, `compose`, `settings`, `calendar`) | Проверяется по расписанию (раз в неделю) и вручную, не обязательное условие слияния: [browsers.yml](../.github/workflows/browsers.yml), `make e2e-browsers`. Локально 2026-12-22 вместе с Chromium прошли 45 из 45 сценариев | `frontend/playwright.config.ts` (`crossBrowser`) |
| Safari / WebKit (Playwright, «Desktop Safari») | **Не проверялось.** WebKit не возвращает серверу куки `__Host-` (Secure) по обычному `http://localhost`: вход невозможен, а на https в CI пока ничего не поднято. Проект WebKit включается в `playwright.config.ts`, только если `VINETTE_E2E_URL` начинается с `https://` (например, образ за TLS-прокси). Вручную в Safari и на iOS не открывалось | `frontend/playwright.config.ts` |
| Edge, мобильные браузеры, Safari на iOS | Не проверялось. Интерфейс использует стандартные возможности современных браузеров (Web Crypto, Service Worker, IndexedDB); расхождения возможны, прежде всего в PWA и уведомлениях | — |
| Шифрование писем в браузере (PGP, S/MIME): закрытые ключи только в IndexedDB этого браузера | Проверяется модульными тестами (Vitest); в Chromium не прогоняется как сквозной сценарий | [ADR-0027](adr/0027-pgp-and-smime.md) |

## Что проверяет CI

Каждый PR: `make check` (`make lint`, `make test`, `make build`, бюджет размера), покрытие с храповиком и отчёт о числе тестов, e2e Playwright, интеграционные тесты на Dovecot и Redis, Helm (lint, установка, HA, мониторинг), сборка и сканирование образа, CodeQL, аудит зависимостей, поиск секретов в истории, итоговое задание «CI result». По расписанию или вручную: мутационные тесты `Vinette.Core`, Schemathesis и ZAP, длинные fuzz-тесты, тест обновления, нагрузочный прогон, Lighthouse, Scorecard. Подробности — [testing.md](testing.md), [releasing.md](releasing.md).

## Что не проверяет никто

Нагрузка на целевом железе (таблица ждёт первого прогона, [performance.md](performance.md)), независимый тест на проникновение ([security-audit.md](security-audit.md)), пилот на реальных пользователях ([pilot-checklist.md](pilot-checklist.md)), отказ узла Redis посреди записи для хранилищ ключей и очереди. Эти пункты — открытая работа, не гарантии.
