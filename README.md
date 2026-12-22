# Vinette

[![CI](https://github.com/F1nn17/vinette/actions/workflows/ci.yml/badge.svg)](https://github.com/F1nn17/vinette/actions/workflows/ci.yml)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

Vinette — self-hosted веб-клиент почты (в одном ряду с Roundcube и SnappyMail) для собственного почтового сервера на связке Postfix + Dovecot + Rspamd.

Браузер не умеет работать с IMAP и SMTP, поэтому бэкенд Vinette — шлюз: он держит IMAP-соединения пользователей, отправляет почту через SMTP submission, разбирает MIME и отдаёт фронтенду REST API и real-time события. Поставляется одним артефактом: SPA собирается и раздаётся самим бэкендом (один процесс, один origin).

- **White-label:** название, логотип и акцентный цвет задаются в конфигурации; по умолчанию — бренд Vinette, [как настроить](docs/white-label.md).
- **Просто для пользователей:** в интерфейсе нет технического жаргона.
- **Безопасно:** письма — недоверенный контент. HTML санитайзится на сервере и показывается только в изолированном iframe.

## Что умеет

- **Чтение:** папки, список писем с виртуальной прокруткой, кодировки (KOI8-R, Windows-1251 и др.), вложения, скрытые внешние картинки, проверка отправителя.
- **Действия:** прочитано, флажок, перенос, удаление с отменой, метки, пакетные операции, горячие клавиши.
- **Поиск** по теме, адресам и тексту, в том числе по кириллице.
- **Написание:** редактор, ответ и пересылка, быстрый ответ, черновики с автосохранением, вложения, подписи, уведомления о прочтении, **отложенная отправка**.
- **Обновления в реальном времени** без перезагрузки страницы.
- **Установка как приложение** (PWA): значок на рабочем столе или телефоне, оболочка открывается без сети (письма офлайн не хранятся), новая версия предлагается кнопкой «Обновить»; **уведомления** о новой почте, пока приложение открыто в фоне (включаются в «Настройках», по умолчанию без отправителя и темы), число непрочитанных в заголовке вкладки.
- **Настройки:** язык (русский, английский (американский), немецкий, французский, испанский, армянский; [как добавить язык](docs/translating.md)), плотность списка, цвета меток, уведомления о новой почте; **доступность** по WCAG 2.2 AA.
- **Поставка:** образ Docker (без root, файловая система только для чтения, подпись и SBOM), Helm-чарт, архив с systemd-юнитом.

Что ещё не умеет и какие есть ограничения: [ROADMAP.md](ROADMAP.md), [docs/architecture.md](docs/architecture.md). Один экземпляр за TLS-прокси работает из коробки; несколько экземпляров (высокая доступность) — только с Redis и профилем `ha.enabled` Helm-чарта ([docs/helm.md](docs/helm.md), [ADR-0007](docs/adr/0007-multiple-instances.md), [ADR-0032](docs/adr/0032-redis-cas-for-critical-state.md)). Что с чем проверено, а что нет — [docs/support-matrix.md](docs/support-matrix.md). Сначала прочтите [руководство администратора](docs/admin-guide.md).

## Быстрый старт разработчика

Нужны: GNU Make, .NET SDK (версия в [backend/global.json](backend/global.json)), Node.js LTS с corepack, Docker (для тестового почтового сервера и образа).

```bash
make setup      # dotnet restore + pnpm install
make dev        # бэкенд (http://localhost:5080) и фронтенд (http://localhost:5173) параллельно
make check      # lint + test + build — ровно то, что гоняет CI
```

Тестовый почтовый сервер с готовыми ящиками (логин `alice` / пароль `alice-pass`, логин `bob` / пароль `bob-pass`; адреса `alice@vinette.test` и `bob@vinette.test`):

```bash
docker compose -f deploy/docker/compose.dev.yaml up -d
```

Нужны IMAP-расширения (SPECIAL-USE, IDLE, QRESYNC, QUOTA, METADATA)? Используйте почту на настоящем Dovecot (логин — полный адрес, пароли те же), одновременно с GreenMail не запускать:

```bash
make dev-mail         # запустить (и адресную книгу Radicale на :5232)
make dev-mail-check   # проверить расширения IMAP
make dev-mail-down    # остановить и удалить данные
make seed             # загрузить тестовые письма в ящики alice и bob (нужен Python 3)
```

Сквозные тесты в браузере (один раз: `cd frontend && pnpm exec playwright install chromium`):

```bash
make e2e              # поднимает почту, бэкенд и фронтенд и прогоняет Playwright
```

Все цели Makefile: `make help`. На Windows GNU Make удобнее запускать из Git Bash или WSL.

## Запуск

Docker (образ из GitHub Container Registry), пример — [deploy/docker/compose.yaml](deploy/docker/compose.yaml):

```bash
docker compose -f deploy/docker/compose.yaml up -d
```

Голое железо — юнит [deploy/systemd/vinette.service](deploy/systemd/vinette.service), конфигурация — по образцу [deploy/config/appsettings.example.json](deploy/config/appsettings.example.json).

Конфигурация читается по цепочке: `appsettings.json` → переменные окружения с префиксом `VINETTE_` (вложенность через `__`, например `VINETTE_Imap__Host`) → необязательный файл по пути из `VINETTE_CONFIG`.

## Документация

- [docs/install-bare-metal.md](docs/install-bare-metal.md) — установка на голое железо (systemd)
- [docs/admin-guide.md](docs/admin-guide.md) — руководство администратора: все настройки, данные, журнал, обновление
- [docs/mail-server.md](docs/mail-server.md) — требования к почтовому серверу
- [docs/backup-and-update.md](docs/backup-and-update.md) — резервные копии, восстановление, обновление
- [docs/backup-restore.md](docs/backup-restore.md) — полный перечень данных, скрипты копии и восстановления, порядок для дежурного
- [docs/upgrade.md](docs/upgrade.md) — обновление между выпусками: что проверено, переход на Redis, откат
- [docs/reverse-proxy.md](docs/reverse-proxy.md) — HTTPS и reverse proxy (nginx, Caddy, Traefik)
- [docs/white-label.md](docs/white-label.md) — свой бренд
- [docs/data-protection-keys.md](docs/data-protection-keys.md) — шифрование ключей
- [docs/releasing.md](docs/releasing.md) — как выпускается версия и как проверить выпуск пробным тегом
- [docs/accessibility.md](docs/accessibility.md) — аудит доступности (WCAG 2.2 AA)
- [docs/helm.md](docs/helm.md) — установка в Kubernetes (Helm-чарт)
- [docs/image-security.md](docs/image-security.md) — образ: read-only, скан уязвимостей, SBOM, подпись
- [docs/threat-model.md](docs/threat-model.md) — модель угроз (STRIDE)
- [docs/gdpr.md](docs/gdpr.md) — какие данные хранятся, сроки, как удалить
- [docs/support-policy.md](docs/support-policy.md) — версии, сроки исправлений, обновление
- [docs/support-matrix.md](docs/support-matrix.md) — что с чем работает и что из этого проверяется
- [docs/pilot-checklist.md](docs/pilot-checklist.md) — что настроить и проверить перед пилотом
- [docs/runbook.md](docs/runbook.md) — что делать, когда что-то не так
- [docs/architecture.md](docs/architecture.md) — архитектура
- [docs/adr/](docs/adr/) — архитектурные решения (стек, лицензия)
- [docs/design/](docs/design/README.md) — дизайн-спецификация ([DESIGN.md](docs/design/DESIGN.md))
- [ROADMAP.md](ROADMAP.md), [CHANGELOG.md](CHANGELOG.md)
- [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md), [AGENTS.md](AGENTS.md)

## Лицензия

Apache License 2.0 — см. [LICENSE](LICENSE) и [NOTICE](NOTICE).
