# AGENTS.md

Рабочая инструкция для агентов и людей. Короткие императивные правила; детали — по ссылкам.

## 1. О проекте

Vinette — self-hosted веб-клиент почты для Postfix + Dovecot + Rspamd. Бэкенд (ASP.NET Core, .NET 11) — шлюз: держит IMAP-соединения, отправляет почту через SMTP submission, разбирает MIME. Фронтенд — React SPA, которую раздаёт тот же процесс. Письма — недоверенный контент. White-label: бренд задаётся конфигурацией.

- [README.md](README.md) — быстрый старт
- [ROADMAP.md](ROADMAP.md) — вехи и задачи (VIN-xxx)
- [docs/architecture.md](docs/architecture.md) — архитектура
- [docs/design/DESIGN.md](docs/design/DESIGN.md) — дизайн-спецификация
- [docs/adr/](docs/adr/) — архитектурные решения (стек: [ADR-0002](docs/adr/0002-technology-stack.md)); лицензия — Apache-2.0
- [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md), [CHANGELOG.md](CHANGELOG.md)

## 2. Порядок работы над задачей

В одной ветке — от одной до трёх задач за раз (одна ветка, один PR). Бери вместе задачи одной темы или те, что правят одни и те же места (ROADMAP.md, CHANGELOG.md, один документ): так меньше веток и меньше конфликтов. Больше трёх в ветку не клади: PR должен читаться.

1. Возьми первые незакрытые задачи текущей вехи (одну–три, или те, что назвал владелец) и отметь каждую `[~]` в ROADMAP.md. Проверь, что зависимости закрыты. Задачу, которой нужно решение владельца (раздел 3), не клади в ветку, пока ответа нет.
2. **Перед созданием ветки обнови `main`:** `git fetch origin`, затем создавай ветку от свежего `origin/main` — `git switch -c feat/VIN-012-short-name origin/main` (также `fix/…`, `docs/…`, `refactor/…`); для нескольких задач — `docs/VIN-127-132-short-name`. Не ветвись от другой рабочей ветки и от устаревшего локального `main`. Если ветка нужна поверх ещё не влитой — спроси владельца.
3. Сначала сориентируйся по графу кода, если он есть (см. «Навигация по коду» в разделе 4), а не перебирай файлы. До кода напиши план из 3–7 пунктов. Если в плане есть пункт из раздела 3 — остановись и спроси владельца.
4. Реализуй небольшими коммитами, сразу с тестами. По отдельному коммиту (или нескольким) на каждую задачу ветки: так у каждой есть свой хэш для отметки.
5. Прогони `make check`. Не сдавай работу с красным `make check`.
6. Обнови CHANGELOG, секция `[Unreleased]` (раздел 7).
7. Отметь каждую задачу `[x]` с датой и коротким хэшем её коммита: `[x] **VIN-012 · …** (2026-10-08, 1a2b3c4)`. Счётчик вехи в таблице ROADMAP.md обнови один раз на всю ветку.
8. Выдай краткий отчёт: что сделано (по задачам), что проверено, что не сделано, что требует решения владельца.

Если задача больше 2 дней — разбей её на подзадачи (новые ID), обнови ROADMAP.md и продолжай с первой.
Не чини побочное в той же ветке: заведи задачу в ROADMAP.md. Не переиспользуй ID.

## 3. Когда остановиться и спросить владельца

Не продолжай, пока нет ответа, если задача требует:

- **новой зависимости** NuGet или npm — предложи её с обоснованием, лицензией и альтернативами (раздел 13, «Лицензии»);
- **несовместимого изменения API** (`/api/v1`);
- **изменения стека или архитектуры** — сначала ADR;
- **хранения учётных данных** и всего, что касается безопасности;
- **изменения дизайна** (см. раздел 11);
- **удаления функциональности**.

Задачи в ROADMAP.md с пометкой «Требует решения владельца» или «Нужно согласие владельца» относятся сюда же. Для остального выбирай разумное решение сам и записывай его в отчёте.

## 4. Сборка и запуск

### Окружение

GNU Make, .NET SDK (версия в [backend/global.json](backend/global.json)), Node.js LTS с corepack (pnpm закреплён полем `packageManager`), Docker. На Windows запускай `make` из Git Bash или WSL.

### Цели Makefile

| Цель | Что делает |
| --- | --- |
| `make setup` | `dotnet restore` + `pnpm install --frozen-lockfile` |
| `make dev` | бэкенд (`http://localhost:5080`) и фронтенд (`http://localhost:5173`) параллельно |
| `make build` | сборка бэкенда (Release) и фронтенда |
| `make test` | модульные тесты бэкенда, фронтенда и скриптов `scripts/` (Docker не нужен) |
| `make test-integration` | интеграционные тесты бэкенда против настоящего Dovecot в контейнере (Testcontainers; нужен Docker, ~1 мин) |
| `make lint` | `dotnet format --verify-no-changes`, ESLint, Prettier, `check-version`, `check-licenses` |
| `make check-version` | версия бэкенда (`Directory.Build.props`) совпадает с `frontend/package.json` и с `version`/`appVersion` Helm-чарта |
| `make release-check` | что машина может проверить перед тегом релиза (версии, вехи ROADMAP, CHANGELOG) и список того, что отмечает владелец; ничего не меняет, тег не ставит ([docs/releasing.md](docs/releasing.md)) |
| `make check-bundle` | собранный фронтенд укладывается в бюджет размера (после `make build`; бюджеты и измерения — [docs/performance.md](docs/performance.md)); входит в `make check` |
| `make third-party-licenses` | переписать `THIRD-PARTY-LICENSES.md` (что входит в поставку и под какими лицензиями); `make check-licenses` падает, если файл устарел: после смены зависимостей запусти и закоммить |
| `make check-licenses` | лицензии всех зависимостей NuGet и npm совместимы с Apache-2.0 (политика — `scripts/license-policy.mjs`; нужен `make setup`) |
| `make check-file-size` | называет исходные файлы длиннее 800 строк (предупреждение в PR, не ошибка); входит в `make lint` |
| `make check-pins` | действия CI закреплены SHA коммита, внешние `FROM` — дигестом, образы dev-compose — точной версией (`scripts/check-pins.mjs`); входит в `make lint` |
| `make check-observability` | правила оповещений и панель в `deploy/observability` совпадают с копиями в чарте, каждая метрика `vinette_*` описана в [docs/observability.md](docs/observability.md); входит в `make lint` |
| `make check-openapi` | пересобирает OpenAPI и типы TypeScript и падает, если они отличаются от закоммиченных (после правки API запусти `make api-types` и закоммить); в CI — шаг после `make check` |
| `make check-docs` | счётчики вех в ROADMAP.md совпадают с задачами, относительные ссылки в Markdown ведут на существующие файлы, `make …` из AGENTS.md и README.md — цели Makefile (`scripts/check-docs.mjs`); входит в `make lint` |
| `make check-quarantine` | в карантине e2e (`frontend/e2e/quarantine.json`) нет записей без владельца и с истёкшим сроком; входит в `make lint` |
| `make coverage` | модульные тесты с покрытием и отчётом о числе тестов; падает ниже границ `scripts/coverage-baseline.json` и `scripts/test-baseline.json` ([docs/testing.md](docs/testing.md)); в CI — отдельное задание, в `make check` не входит |
| `make fuzz` | фаззер с покрытием для разбора писем и санитайзера (SharpFuzz и libFuzzer, только Linux x86-64; `FUZZ_SECONDS` на цель; [docs/testing.md](docs/testing.md)); каждую ночь в CI (`fuzz.yml`), в `make check` не входит |
| `make format` | автоформатирование |
| `make check` | lint + test + build — ровно то, что гоняет CI |
| `make api-types` | OpenAPI бэкенда → TypeScript-типы (`frontend/src/shared/api/schema.d.ts`) |
| `make dev-mail` | dev-почта на Dovecot (docker-mailserver): `alice@vinette.test` / `alice-pass` |
| `make dev-mail-check` | проверить IMAP-расширения dev-почты (SPECIAL-USE, IDLE, MOVE, CONDSTORE, QRESYNC, QUOTA, ID, METADATA) |
| `make dev-mail-down` | остановить dev-почту и удалить её данные |
| `make seed` | загрузить тестовые письма из `backend/tests/fixtures` в ящики alice и bob (идемпотентно; нужен Python 3) |
| `make seed-reset` | удалить загруженные ранее письма и загрузить заново |
| `make backup-test` | копия → удаление тома → восстановление настоящего контейнера Vinette против dev-почты на Dovecot (нужны `make dev-mail`, `make docker`, Docker и Node 24): второй шаг, метка, отложенное письмо и ключ для скриптов должны пережить восстановление, а тот же архив без ключей — провалить проверку; скрипты `scripts/backup.sh`, `scripts/restore.sh`, порядок — [docs/backup-restore.md](docs/backup-restore.md); в CI — задание «Backup and restore»; в `make check` не входит |
| `make load-test` | нагрузочный прогон работающего Vinette (`LOAD_ARGS="--users 50 --duration 120"`; программа `backend/tests/Vinette.LoadTest`, без зависимостей; бюджеты и порядок — [docs/performance.md](docs/performance.md)); в `make check` не входит, в CI — ручное задание «Load test» |
| `make e2e` | Playwright e2e: поднимает dev-почту и загружает в неё тестовые письма (`E2E_MAIL=0` — не трогать), запускает бэкенд и Vite, прогоняет `frontend/e2e` |
| `make e2e-browsers` | ключевые сценарии (`auth`, `reading`, `compose`, `settings`, `calendar`) ещё и в Firefox (`VINETTE_E2E_BROWSERS=all`; браузер: `pnpm exec playwright install firefox`); WebKit — только если `VINETTE_E2E_URL` начинается с `https://` (по http://localhost он не возвращает куки `__Host-`); в CI — необязательное задание «Browsers» раз в неделю и вручную ([docs/support-matrix.md](docs/support-matrix.md)) |
| `make docker` | образ `vinette:dev` |
| `make helm-ha-check` | профиль высокой доступности Helm-чарта в кластере текущего контекста kubectl (kind; образ `vinette:dev` загружен в него): два пода и Redis, обновление и потеря пода без единого неудачного запроса, отказ и возврат Redis (`scripts/helm-ha-check.sh`; в CI — задание «Helm chart»; [docs/helm.md](docs/helm.md)) |
| `make upgrade-test` | обновление с выпуска (`FROM_REF`, по умолчанию последнего) в одноразовом кластере (kind; образ `vinette:dev` загружен) и откат: данные, `helm upgrade` с файлами или переносом в Redis (`MODE`), проверка, `helm rollback` (`scripts/upgrade-test.sh`; в CI — `.github/workflows/upgrade-test.yml`: из каждого выпуска, при изменении `deploy/` и хранилищ, раз в неделю, по запросу; [docs/upgrade.md](docs/upgrade.md)) |
| `make dr-drill` | учение восстановления: копия → удаление всего → восстановление и проверка, с измерением времени (`scripts/dr-drill.sh`; Docker и образ `vinette:dev`; в CI — `dr-drill.yml` раз в неделю; [docs/disaster-recovery.md](docs/disaster-recovery.md)) |
| `make redis-sentinel-test` | отказ мастера Redis за Sentinel: что отвечает Vinette и что теряется (`scripts/redis-sentinel-test.sh`; там же) |
| `make check-alerts` | `promtool test rules` для `PrometheusRule` чарта (нужны helm и Docker; в CI — задание «Helm chart») |
| `make policy-test` | политики подписи из `deploy/policy` в одноразовом кластере kind: подписанный образ принят, неподписанный отклонён (`policy-test.yml`; [docs/image-security.md](docs/image-security.md)) |
| `make scan-image` | скан образа `vinette:dev` на уязвимости (Trivy в Docker; `SBOM=файл.json` — ещё и состав образа); уязвимость HIGH или CRITICAL с исправлением даёт ошибку; в CI и релизе то же ([docs/image-security.md](docs/image-security.md)) |
| `make package` | архив для установки на голое железо: `artifacts/vinette-X.Y.Z.tar.gz` (приложение с фронтендом, unit-файл, образец конфигурации) и `.sha256` |
| `make clean` | удалить артефакты сборки |

### Dev-среда

```bash
docker compose -f deploy/docker/compose.dev.yaml up -d   # тестовая почта GreenMail
make dev
```

| Ящик | Логин | Пароль |
| --- | --- | --- |
| `alice@vinette.test` | `alice` | `alice-pass` |
| `bob@vinette.test` | `bob` | `bob-pass` |

GreenMail принимает логин **без** `@домен`; Dovecot в продакшене — полный адрес. Порты: IMAP 3143 (IMAPS 3993), SMTP 3025 (SMTPS 3465), API GreenMail 8081. Dev-конфигурация бэкенда — `appsettings.Development.json` (без шифрования, только локально). Фронтенд проксирует `/api`, `/hubs`, `/branding`, `/manifest.webmanifest` на бэкенд.

GreenMail не умеет часть расширений IMAP (SPECIAL-USE, QRESYNC и др.). Для них есть dev-почта на настоящем Dovecot 2.4 + Postfix (`make dev-mail`, файл [compose.dovecot.yaml](deploy/docker/compose.dovecot.yaml)):

| Ящик | Логин (полный адрес) | Пароль |
| --- | --- | --- |
| `alice@vinette.test` | `alice@vinette.test` | `alice-pass` |
| `bob@vinette.test` | `bob@vinette.test` | `bob-pass` |

Порты те же, что у GreenMail (IMAP 3143, IMAPS 3993, SMTP 3025, submission 3587, SMTPS 3465), плюс ManageSieve 4190 (фильтры, `Filters:Enabled`), поэтому два сервера одновременно не запускай. Для IMAPS и submission используется самоподписанный сертификат (`mail.vinette.test`, `localhost`) — клиент в dev должен его принимать. Незашифрованный IMAP на 3143 разрешён только для dev. Первый запуск скачивает образ около 1 ГБ и стартует около минуты. В dev-почте включены IMAP ACL и общее пространство имён (`shared/<владелец>/…`, [dovecot-acl.cf](deploy/docker/dev-mail/dovecot-acl.cf)), поэтому разделитель папок в ней — `/`; поделиться папкой: `docker exec <контейнер> doveadm acl set -u alice@vinette.test Имя user=bob@vinette.test lookup read` (Vinette показывает такие папки при `SharedMailboxes:Enabled`). После обновления образца пересоздай контейнер: `make dev-mail-down && make dev-mail`.


### e2e

`make e2e` (Playwright, `frontend/e2e`): smoke, сценарии входа и чтения (`reading.spec.ts`: открыть письмо, вложения, скрытые картинки, мошенническое и враждебное письмо); «отправка» (`compose.spec.ts`: написать, отправить, письмо в «Отправленных» и во «Входящих», черновик убран). `make e2e` сам загружает тестовые письма (`make seed`), поэтому сценарии чтения опираются на ящик bob с фикстурами. Конфигурация [playwright.config.ts](frontend/playwright.config.ts) сама запускает бэкенд (Development, порт 5080) и Vite (порт 5173); уже запущенные серверы переиспользуются. Если Playwright не успевает поднять серверы (или `node.exe` не достаёт до localhost, и Vite отдаёт 502), собери фронтенд, положи `frontend/dist` в `backend/src/Vinette.Api/wwwroot` (не коммить), запусти бэкенд сам и укажи `VINETTE_E2E_URL=http://localhost:5080`. Тестировать готовый экземпляр (например, контейнер): `VINETTE_E2E_URL=http://localhost:8080 pnpm e2e` в `frontend/` — серверы тогда не стартуют. Хелперы — `e2e/helpers.ts` (`accounts`, `waitForAppReady`, `signIn`). Браузер ставится один раз: `pnpm exec playwright install chromium` в `frontend/`. Отчёты и трейсы — в `frontend/test-results` и `frontend/playwright-report` (в git не попадают).

### Docker и голое железо

- Образ: `make docker`; запуск — [deploy/docker/compose.yaml](deploy/docker/compose.yaml); порт 8080, non-root, ключи Data Protection в томе `/data`; запускается с `--read-only --cap-drop ALL` (писать нужно только в `/data`, временные файлы — `/data/tmp`).
- Kubernetes: Helm-чарт [deploy/helm/vinette](deploy/helm/vinette), описание — [docs/helm.md](docs/helm.md); `helm lint --strict` и установка в kind идут в CI (задание «Helm chart»). Версия чарта (`version` и `appVersion` в `Chart.yaml`) совпадает с версией продукта.
- Голое железо: [deploy/systemd/vinette.service](deploy/systemd/vinette.service); пользователь `vinette`, конфиг `/etc/vinette`, данные `/var/lib/vinette`.

### Навигация по коду (graphify)

Необязательный локальный инструмент: граф символов и вызовов проекта ([graphify](https://github.com/Graphify-Labs/graphify), PyPI-пакет `graphifyy` с двумя `y`, лицензия Apache-2.0/MIT). Он нужен, чтобы быстро найти, где что лежит и кто кого вызывает, не читая десятки файлов. В поставку и в зависимости проекта он не входит, граф в git не коммитится.

```bash
uv tool install graphifyy                       # один раз; нужен Python 3.11+ и uv
export PATH="$PATH:$HOME/.local/bin"            # если программа не находится
cat >> .git/info/exclude <<'EOF'                # локально, в git не попадает
graphify-out
.graphifyignore
.graphify_root
EOF
cat > .graphifyignore <<'EOF'                   # что графу не нужно
node_modules
bin
obj
dist
test-results
playwright-report
.git
.claude
*.png
frontend/src/shared/api/schema.d.ts
backend/openapi
EOF
export GRAPHIFY_BACKEND=none GRAPHIFY_QUERY_LOG_DISABLE=1
graphify update .                               # построить или обновить граф: офлайн, без ключей, около минуты
```

Искать так, из корня репозитория:

- `graphify explain "ComposeScreen"` — узел, файл и строка, кто его вызывает и кого вызывает;
- `graphify path "A" "B"` (с `--undirected`, если направленного пути нет) — как два символа связаны;
- `graphify-out/GRAPH_REPORT.md` — крупные группы кода (сообщества) и коммит, по которому построен граф; сравни его с `git rev-parse HEAD`.

Правила:

- Граф устаревает: после своих правок и перед работой над задачей обнови его (`graphify update .`).
- Граф не видит границу фронтенд ↔ бэкенд: вызовы API ищи по строке адреса (`/api/v1/messages`) и по `schema.d.ts`/OpenAPI. Файлы без символов (часть e2e) он тоже пропускает. Граф подсказывает, где смотреть, а не заменяет чтение кода: перед правкой открой сам файл.
- Не запускай `graphify install`, `graphify hook install` и `graphify claude install`: они ставят хуки в настройки ассистента (в строгом режиме хуки могут блокировать чтение и поиск) и git-хуки.
- Не запускай `graphify extract` и `graphify add` и не задавай ключи LLM для graphify: они отправляют содержимое файлов провайдеру. Код разбирается локально, и этого достаточно.
- Не коммить `graphify-out/` и `.graphifyignore` без согласия владельца.

### Конфигурация

Слои по возрастанию приоритета: `appsettings.json` → переменные окружения `VINETTE_*` (вложенность через `__`, например `VINETTE_Imap__Host`) → файл по пути из `VINETTE_CONFIG`. Образец — [deploy/config/appsettings.example.json](deploy/config/appsettings.example.json). Новый ключ: класс Options с валидацией, запись в примере и в документации.

### Подводные камни

- Команды `dotnet` запускай из `backend/` (там `global.json`); тесты — `dotnet test --solution Vinette.sln`, без `-nologo` (на .NET 10 используется Microsoft.Testing.Platform).
- TypeScript закреплён на 6.0.x (typescript-eslint не поддерживает 7).
- Если на машине трафик `node.exe` к localhost перехватывает прокси-утилита (например, ProxyBridge), Playwright падает с `socket hang up`/502, а `curl` работает: добавь localhost и 127.0.0.1 в исключения утилиты.
- `make seed` берёт `python3`, иначе `python`; если на Windows `python3` — заглушка Microsoft Store, запусти `make seed PYTHON=python`.

## 5. Git

- Коммиты — [Conventional Commits](https://www.conventionalcommits.org/) на английском, до 72 символов, повелительное наклонение: `feat`, `fix`, `refactor`, `perf`, `test`, `docs`, `build`, `ci`, `chore`, `security`.
- Scope: `backend` | `frontend` | `deploy` | `docs`. Пример: `feat(backend): add folder list endpoint`.
- Не ставь в коммитах строку `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>` (и другие `Co-Authored-By` с Claude).
- `main` всегда зелёный. Изменения попадают в `main` только через PR со squash-слиянием; заголовок PR — Conventional Commit. Не пушь в `main` напрямую, не переписывай опубликованную историю.
- PR: заполни шаблон; укажи все VIN-xxx ветки. Заголовок PR — Conventional Commit главной задачи (при нескольких — общая тема, например `docs: add the mail server and backup guides`).
- Релизные теги: `vX.Y.Z`.
- Коммить, пушь и открывай PR только когда это попросил владелец или это явно входит в задачу.

## 6. Версии и релизы

- SemVer. Единый источник версии — `VersionPrefix` в [backend/Directory.Build.props](backend/Directory.Build.props); версия в `frontend/package.json` и `version`/`appVersion` в `deploy/helm/vinette/Chart.yaml` совпадают с ней (проверка в CI — VIN-015, `make check-version`).
- Порядок выпуска и пробный тег с суффиксом (`v0.1.0-rc.1`, образ без `latest`, релиз pre-release): [docs/releasing.md](docs/releasing.md).
- Релиз: перенеси `[Unreleased]` в `[X.Y.Z] - ГГГГ-ММ-ДД`, подними версию, закоммить, поставь тег `vX.Y.Z`. `release.yml` проверит, что тег совпадает с версией, соберёт образ с тегами `X.Y.Z`, `X.Y`, `latest` и создаст GitHub Release из секции CHANGELOG.
- Тег ставит и пушит только владелец или по его прямому указанию.

## 7. CHANGELOG

- Формат [Keep a Changelog](https://keepachangelog.com/en/1.1.0/): `Added`, `Changed`, `Deprecated`, `Removed`, `Fixed`, `Security`.
- Пиши для пользователей и администраторов: что изменилось в поведении, конфигурации, API. Не пересказывай коммиты и не упоминай внутренние рефакторинги.
- Каждая задача, меняющая поведение, добавляет строку в `[Unreleased]`. Язык — английский, как в существующих записях.

## 8. Backend

- Async до конца, `CancellationToken` через все слои; без `.Result`, `.Wait()`, `GetAwaiter().GetResult()`.
- DI; настройки — классы Options с валидацией при старте.
- Ошибки — ProblemDetails (RFC 9457) с понятным кодом; без утечки внутренних деталей.
- Структурированные логи (JSON, поля, а не склейка строк); без секретов (раздел 10).
- MailKit используется **только** в `Vinette.Mail`; остальной код работает через интерфейсы `Vinette.Core`. `Vinette.Core` не зависит от MailKit.
- Один `ImapClient` никогда не используется параллельно: доступ сериализован.
- Идентификатор письма в API — `(folder, uidValidity, uid)`, никогда не порядковый номер.
- Все endpoint'ы и хабы по умолчанию требуют сессии (fallback-политика). Открыть можно только осознанно: `.AllowAnonymous()` плюс запись в `AuthorizationTests.ExpectedAnonymousEndpoints` и обоснование в PR. Пользователь — `ClaimsPrincipal` (имя = адрес ящика); сессия — `HttpContext.GetSession()`.
- Публичный API — только `/api/v1`; OpenAPI — контракт. После изменения API запусти `make api-types` и закоммить результат (`backend/openapi/`, `schema.d.ts`).
- `TreatWarningsAsErrors` включён; не подавляй предупреждения без причины в комментарии.

## 9. Frontend

- Структура по фичам: `src/features/<feature>`; общее — `src/shared`; маршруты и провайдеры — `src/app`.
- Запросы к API — только через `apiRequest`/`apiGet`/`apiPost` из `shared/api/client.ts`: клиент сам подставляет CSRF-токен и разбирает ошибки в `ApiError` (`code`, `correlationId`). Прямой `fetch` к `/api` запрещён.
- Серверное состояние — только TanStack Query; не дублируй его в локальном состоянии.
- Типы API — только сгенерированные (`make api-types`). Ручные DTO запрещены.
- Цвета, отступы, радиусы, шрифты — только из токенов ([tokens.css](frontend/src/styles/tokens.css), утилиты Tailwind из [DESIGN.md](docs/design/DESIGN.md)). Никаких HEX и произвольных цветов в компонентах.
- Все пользовательские строки — через i18n (`ru.json`, `en.json`, ключи в обоих файлах). Русский — язык по умолчанию.
- Строй интерфейс из `src/shared/ui`; недостающий примитив добавляй туда с тестом и записью в `/dev/ui`.
- Доступность — по [DESIGN.md §11](docs/design/DESIGN.md) и [docs/accessibility.md](docs/accessibility.md): имя элемента начинается с его видимого текста (WCAG 2.5.3), у каждого экрана свой заголовок вкладки (`useDocumentTitle`), семантические области, фокус-кольцо, `aria-label` у иконочных кнопок, `label` у полей, цели нажатия ≥ 40/44 px, AA-контраст, `prefers-reduced-motion`.
- Иконки — lucide-react, 18 px, `strokeWidth` 1.8.
- Тяжёлое (редактор письма и подобное) грузится лениво. Код первой загрузки не импортирует его через `index.ts` («barrel») фичи, иначе оно попадёт в главный файл: импортируй нужное напрямую (`@/features/compose/QuickReply`). Бюджет размера проверяет `make check-bundle`.

## 10. Безопасность (жёсткие правила)

Нарушение любого пункта — блокер, не «долг на потом».

- HTML письма — только серверный санитайз + `iframe` с `sandbox` **без** `allow-scripts` и `allow-same-origin`.
- Содержимое писем никогда не вставляется в основной документ (`dangerouslySetInnerHTML` с данными письма запрещён).
- Внешние ресурсы писем (картинки, шрифты, стили) заблокированы по умолчанию; разрешённые загружаются через прокси бэкенда с защитой от SSRF.
- CSP без `unsafe-inline` для скриптов.
- Cookie сессии: `HttpOnly`, `Secure`, `SameSite=Strict`; идентификатор сессии непрозрачный.
- CSRF-защита на всех изменяющих запросах.
- Пароли, токены, cookie и тела писем никогда не попадают в логи, метрики и сообщения об ошибках.
- Rate limiting на вход.
- Пароль пользователя хранится только на сервере и только зашифрованным (Data Protection); в браузер не отправляется.
- Ключи Data Protection — на постоянном хранилище; без них все сессии теряются.
- Вложения отдаются с `Content-Disposition: attachment` и `X-Content-Type-Options: nosniff`; HTML и SVG никогда не отдаются инлайном.
- Не доверяй заголовкам `X-Forwarded-*` от недоверенных источников.
- Уязвимости — через GitHub Security Advisories ([SECURITY.md](SECURITY.md)), не в публичных issues.

## 11. UI

- Никакого технического жаргона для пользователя: IMAP, SMTP, порт, сервер, DKIM, SPF, TLS, UID, MIME и подобное — только в будущей админ-панели. Это проверяет тест `shared/i18n/i18n.test.ts` по словарям `ru.json` и `en.json` (список запрещённых слов — в нём же; расширяй его, а не обходи); те же подстановки (`{{minutes}}`) должны быть в обоих языках.
- Ошибки — на человеческом языке: что случилось и что делать дальше.
- Дизайн меняется только через обновление [DESIGN.md](docs/design/DESIGN.md) **с согласия владельца**. Вёрстка идёт строго по спецификации; при расхождении картинки в `docs/design/screens/` и текста прав текст. Нашёл противоречие или пробел — задай вопрос, не додумывай.

## 12. Тесты

- Бэкенд: xUnit. Фикстуры писем `.eml` — `backend/tests/fixtures` (koi8-r, windows-1251, base64, quoted-printable, вложенный multipart, inline-картинки, вредоносный HTML); у каждой фикстуры описано ожидание.
- Санитайзер покрыт отдельным набором XSS-векторов; новый вектор добавляется данными, а не кодом теста.
- Интеграционные тесты — против реального почтового сервера в Testcontainers: класс помечается `[Integration]` (trait `Category=Integration`) и `[Collection(DovecotFixture.CollectionName)]`, в сборке теста объявляется `[CollectionDefinition(DovecotFixture.CollectionName)] ... : ICollectionFixture<DovecotFixture>`. Общая инфраструктура — проект `backend/tests/Vinette.TestSupport` (контейнер Dovecot, ящики alice и bob, фикстуры писем загружены в INBOX). `make test` Docker не требует и интеграционные тесты пропускает; запускаются `make test-integration`.
- Фронтенд: Vitest + Testing Library для логики и компонентов; каждый примитив `shared/ui` имеет тест.
- e2e: Playwright — сценарии «вход» (готов: `frontend/e2e/auth.spec.ts`, в том числе «Выйти» из меню аккаунта), «чтение» (готов: `frontend/e2e/reading.spec.ts`), «действия» (готов: `frontend/e2e/actions.spec.ts`: удалить и спам с отменой, пакет, флажок, непрочитанное, клавиатура, отказ сервера), «восстановление» (готов: `frontend/e2e/recovery.spec.ts`: сеть пропала и вернулась — плашка, затем актуальный список; обрыв только канала обновлений), «real-time» (готов: `frontend/e2e/realtime.spec.ts`: письмо, пришедшее при открытом ящике, появляется без перезагрузки и двигает счётчик; удалённое извне уходит из списка; своё удаление не даёт повторного чтения списка (эхо); письмо кладётся в ящик командой `docker exec … doveadm save`, поэтому для e2e нужен docker в `PATH`), «метки» (готов: `frontend/e2e/labels.spec.ts`: создать, назначить, найти, переименовать, цвет, удалить), «отправка» (готов: `frontend/e2e/compose.spec.ts`: письмо себе — в «Отправленных» и во «Входящих», черновик убран; сценарий убирает за собой оба письма; бэкенд для e2e ходит на submission dev-почты, порт 3587), «политика безопасности» (готов: `frontend/e2e/csp.spec.ts`: заголовки, вставленный скрипт не выполняется, экраны работают под боевым CSP без нарушений; страница должна приходить с бэкенда или из контейнера), «настройки» (готов: `frontend/e2e/settings.spec.ts`, меню аккаунта открывает их: плотность и язык сохраняются на сервере и применяются сразу; язык переживает перезагрузку). Playwright запускает браузер с локалью `ru-RU`, потому что без выбора язык следует за браузером, «PWA и уведомления» (готов: `frontend/e2e/pwa.spec.ts`: `/sw.js` без кеша и с политикой `worker-src 'self'`, воркер хранит только статику (в кеше нет `/api`, `/hubs`, `/branding`), оболочка открывается без сети, уведомление о новом письме приходит только после кнопки в настройках и без отправителя и темы; `Notification` в e2e подменён; страница должна приходить с бэкенда: у Vite воркера нет), «языки» (готов: `frontend/e2e/languages.spec.ts`: каждый язык выбирается в настройках, экран говорит на нём сразу, `html lang` и выбор переживают перезагрузку, axe по экранам на этом языке; как добавить язык — [docs/translating.md](docs/translating.md)), «доступность» (готов: `frontend/e2e/a11y.spec.ts`: axe-core с правилами WCAG 2.2 A и AA по ключевым экранам, перекомпоновка на 320 px, уменьшение движения, клавиатура и фокус, заголовок вкладки; новый экран добавляй туда, а окна и состояния, открывающиеся действием человека (диалоги настроек, карточки в письме, форма события), — в `frontend/e2e/a11y-screens.spec.ts`; отчёт и ручной чек-лист — [docs/accessibility.md](docs/accessibility.md)), «поиск» (готов: `frontend/e2e/search.spec.ts`: кириллица в теме и в тексте писем koi8-r и windows-1251, поиск в адресе, Escape, пустой результат, клавиша `/`), «контакты» (готов: `frontend/e2e/contacts.spec.ts`: создать, найти, изменить, предложить в «Кому», удалить против настоящего Radicale из `compose.dovecot.yaml`, порт 5232; бэкенд для e2e получает `Contacts__Url`; тест убирает за собой контакты с префиксом «Контакт e2e»), «календарь» (готов: `frontend/e2e/calendar.spec.ts`: создать событие на весь день, увидеть в неделе и в месяце, изменить, пережить перезагрузку, удалить против Radicale из `compose.dovecot.yaml`, он же CalDAV; бэкенд для e2e получает `Calendar__Url`; тест убирает свои события с префиксом «Событие e2e»), «приглашения» (готов: `frontend/e2e/invitations.spec.ts`: письмо-приглашение кладётся в ящик bob через `doveadm save`, карточка «Приглашение на встречу», «Принять», встреча в календаре), «несколько ящиков» (готов: `frontend/e2e/accounts.spec.ts`: боб добавляет ящик элис из меню аккаунта, переключается туда и обратно, отключает; неверный пароль — человеческая ошибка, сессия цела; бэкенд для e2e получает `Accounts__Servers__0__*` — единственный разрешённый сервер `dev` на IMAP 3143 без шифрования и submission 3587, см. `playwright.config.ts`), «написание» (готов: `frontend/e2e/compose-more.spec.ts`: ответ и пересылка открывают редактор с «Re:»/«Fwd:» и цитатой; черновик сохраняется, находится в «Черновиках», продолжается и удаляется; отложенное письмо видно в «Отложенных» и по отмене возвращается в «Черновики»; хелперы — `e2e/compose-helpers.ts`). «общие папки» (готов: `frontend/e2e/shared-folders.spec.ts`: alice даёт bob доступ к папке командой `doveadm acl set` (в контейнере dev-почты), bob видит её в боковой панели с адресом владельца и читает письмо, а закрытой папки не видит; dev-почта имеет ACL и пространство имён `shared` ([dovecot-acl.cf](deploy/docker/dev-mail/dovecot-acl.cf)), разделитель папок в ней — `/`; сценарий убирает за собой), «перенос и ключи» (готов: `frontend/e2e/apps.spec.ts`: письмо загружается в папку из файла и папка скачивается; ключ для скрипта читает ящик, не отправляет при правах «только чтение» и перестаёт работать после отзыва; `playwright.config.ts` включает `AppTokens` и `Webhooks`). «Удалить навсегда» и очистка папок покрыты интеграционными тестами бэкенда, а не e2e: они необратимо стирают тестовые письма. Работают против настоящего Dovecot, который замедляет неверные входы (до ~15 с), поэтому воркер один и таймауты щедрые; бэкенд для e2e запускается с мягкими лимитами (`playwright.config.ts`).
- Покрытие и число тестов только растут: `make coverage` (в CI — своё задание) падает ниже границ `scripts/coverage-baseline.json` и `scripts/test-baseline.json`. Нестабильный e2e-сценарий не «перезапускают до зелёного»: его записывают в `frontend/e2e/quarantine.json` с владельцем, задачей и сроком до 30 дней, и чинят. Подробности — [docs/testing.md](docs/testing.md).
- Баг-фикс начинается с теста, который падает. Тесты не зависят от порядка и от внешней сети.

## 13. Definition of Done

Задача закрыта, только если выполнено всё:

- код + тесты;
- `make check` зелёный;
- все пользовательские строки в i18n (ru и en);
- доступность проверена (клавиатура, `aria-*`, контраст);
- CHANGELOG и ROADMAP обновлены;
- документация обновлена, если менялось поведение, конфигурация или API;
- нет секретов и персональных данных в коде, логах и фикстурах.

**Лицензии зависимостей.** Проект — Apache-2.0. Перед добавлением зависимости проверь лицензию: MIT, BSD, Apache-2.0, ISC — можно; GPL/AGPL — только с согласия владельца (MPL и прочие — спроси). Укажи лицензию в запросе. `make check-licenses` (входит в `make lint`, а значит и в CI) блокирует неподходящие лицензии: допустимы MIT, MIT-0, Apache-2.0, BSD-2/3, 0BSD, ISC, CC0, Unlicense, Zlib, BlueOak, Python-2.0; MPL-2.0 и CC-BY-4.0 — только для инструментов, которые не попадают в поставку. Остальное — только записью с обоснованием в `scripts/license-exceptions.json` **после согласия владельца**.

## 14. Документация

- [docs/architecture.md](docs/architecture.md) — обновляй при изменении границ проектов, потоков данных, модели соединений, сессий, безопасности.
- [docs/adr/](docs/adr/) — новое ADR при любом решении, меняющем стек, лицензию или архитектурные границы. Формат: **контекст → решение → последствия**; файл `NNNN-кратко.md`, статус в заголовке. Принятые ADR не переписывай — заменяй новыми.
- [DESIGN.md](docs/design/DESIGN.md) — только по согласованию с владельцем (раздел 11).
- [README.md](README.md) — при изменении быстрого старта, целей Makefile, требований к окружению.
- [deploy/config/appsettings.example.json](deploy/config/appsettings.example.json) — при каждом новом ключе конфигурации.

## Шпаргалка

```bash
make setup                      # зависимости
make dev                        # бэкенд :5080 + фронтенд :5173
docker compose -f deploy/docker/compose.dev.yaml up -d   # тестовая почта (alice / alice-pass)
make check                      # lint + test + build — перед каждым коммитом
make api-types                  # после изменения API
make format                     # автоформатирование
cd backend && dotnet test --solution Vinette.sln         # только тесты бэкенда
cd frontend && corepack pnpm test                        # только тесты фронтенда
git fetch origin && git switch -c feat/VIN-012-short-name origin/main   # ветка под задачу — от свежего main
git commit -m "feat(backend): add folder list endpoint"  # Conventional Commits
make docker                     # образ vinette:dev
```
