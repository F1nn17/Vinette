# Выпуск релиза

Как выпускается версия Vinette и как проверить сам выпуск пробным тегом (VIN-133). Теги ставит и пушит только владелец проекта или по его прямому указанию ([AGENTS.md](../AGENTS.md), раздел 6).

## Что делает рабочий процесс

Рабочий процесс [release.yml](../.github/workflows/release.yml) запускается при пуше тега `vX.Y.Z` (или `vX.Y.Z-суффикс`):

0. **Допуск (VIN-169):** тег должен стоять на коммите `main`, а рабочие процессы CI (с интеграционными и e2e-тестами) и CodeQL должны успешно завершиться **для этого же коммита**; если они ещё идут, допуск ждёт до 45 минут. Упавший, отменённый или пропущенный запуск, как и тег не на `main`, останавливают выпуск до сборки: ничего не опубликовано. Исправьте причину (или дождитесь запуска) и поставьте тег заново. Проверка — `scripts/release-gate.mjs` (с тестом).
1. **Проверка:** версия в теге совпадает с `VersionPrefix` в `backend/Directory.Build.props` (у пробного тега суффикс отбрасывается), затем `make check` (проверки, тесты, сборка, бюджет размера).
2. **Скан образа:** образ собирается для `linux/amd64`, Trivy ищет уязвимости; уязвимость HIGH или CRITICAL с исправлением останавливает выпуск, ничего не опубликовано ([image-security.md](image-security.md)).
3. **Публикация образа** в `ghcr.io/f1nn17/vinette` для `linux/amd64` и `linux/arm64` с тегами `X.Y.Z`, `X.Y`, `latest`.
4. **SBOM, подпись:** список компонентов образа (SPDX), подпись cosign и аттестация SBOM к образу.
5. **Заметки:** текст релиза берётся из раздела `[X.Y.Z]` файла [CHANGELOG.md](../CHANGELOG.md).
6. **Архив** для установки на голое железо (`vinette-X.Y.Z.tar.gz` и `.sha256`, в нём LICENSE, NOTICE, THIRD-PARTY-LICENSES.md) и **GitHub Release** с архивом, суммой и SBOM.

Права разделены (VIN-153). Код зависимостей (`pnpm install`, `dotnet restore`, сборка) выполняют задания `check` и `package` — с токеном только на чтение, без `packages: write`, `contents: write` и `id-token`. Архив собирает `package` и передаёт заданию `publish` как артефакт. Привилегированное `publish` (запись в ghcr.io, подпись cosign, создание Release) сам проект не собирает вне контейнера образа: оно только строит образ из Dockerfile, подписывает и публикует. Токен не сохраняется в `.git` (`persist-credentials: false`). Кеш сборки образа в релизе не используется, чтобы кеш из PR не мог попасть в выпущенный образ (VIN-154).

## Закрепление версий (VIN-154)

Все `uses:` в рабочих процессах закреплены по SHA коммита с комментарием `# vX`, базовые образы Dockerfile — по `sha256`-дайджесту (`node`, `dotnet/sdk`, `dotnet/aspnet`). Тег или образ с тем же именем подменить уже нельзя. Обновляет их Dependabot (`github-actions`, `docker`): он понимает такую запись и в пулл-реквесте меняет и SHA, и комментарий. Проверить, что выпуск наш: подпись образа и аттестацию происхождения (`cosign verify`, `gh attestation verify oci://ghcr.io/f1nn17/vinette:X.Y.Z --owner F1nn17`, см. [image-security.md](image-security.md)); архив: `cosign verify-blob --bundle vinette-X.Y.Z.tar.gz.sigstore.json --certificate-identity-regexp '^https://github.com/F1nn17/Vinette/' --certificate-oidc-issuer https://token.actions.githubusercontent.com vinette-X.Y.Z.tar.gz` и `gh attestation verify vinette-X.Y.Z.tar.gz --owner F1nn17` (`.sha256` рядом защищает только от повреждения, не от подмены).

Автоматические проверки безопасности (VIN-161): CodeQL (C# и TypeScript, раз в неделю и на каждый PR), задание «Dependency audit» (NuGet с транзитивными пакетами, npm без инструментов: HIGH и CRITICAL роняют CI), скан образа (HIGH и CRITICAL с исправлением роняют сборку и релиз; раз в неделю образ собирается заново и проверяется, «Image scan»). В репозитории включены Secret scanning и Push protection; CodeQL и «Dependency audit» можно сделать обязательными проверками для `main`.

Закрепить новое действие вручную: `git ls-remote https://github.com/<владелец>/<действие>.git refs/tags/<тег>`; образ: `docker buildx imagetools inspect <образ>:<тег>`.

## Пробный выпуск (тег с суффиксом)

Тег с суффиксом (`v0.1.0-rc.1`) проходит тот же путь, но безопасно для пользователей:

- образ получает **только** свой тег `0.1.0-rc.1`: ни `0.1`, ни `latest` не меняются;
- GitHub Release помечается как **pre-release**;
- заметки берутся из `[Unreleased]` (раздел версии ещё не закрыт);
- версия продукта в самом образе и архиве — `0.1.0-rc.1`.

Порядок:

```bash
git switch main && git pull
git tag v0.1.0-rc.1 && git push origin v0.1.0-rc.1      # запускает «Release»
```

Что проверить, когда рабочий процесс завершился:

1. Все шаги зелёные (Actions → Release). Упавший шаг прочитайте по журналу.
2. На странице релиза: пометка pre-release, заметки из CHANGELOG, архив, `.sha256`, `vinette-0.1.0-rc.1.spdx.json`.
3. Образ скачивается и запускается ([README.md](../README.md)); `GET /api/v1/health` отвечает версией `0.1.0-rc.1`.
4. Подпись проверяется командами из [image-security.md](image-security.md) (укажите тег `0.1.0-rc.1`).
5. `latest` по-прежнему указывает на прежний образ (или его нет).

Убрать за собой после проверки: удалить релиз и тег (`gh release delete v0.1.0-rc.1 --cleanup-tag`, или на странице релиза), а версию образа `0.1.0-rc.1` — на странице пакета в ghcr.io (Package settings → Delete version). Подпись остаётся в публичном журнале Sigstore; это нормально.

## Настоящий релиз

1. В ветке: перенесите `[Unreleased]` в `[X.Y.Z] - ГГГГ-ММ-ДД` в CHANGELOG, при необходимости поднимите версию (`VersionPrefix`, `frontend/package.json`, `version` и `appVersion` в `deploy/helm/vinette/Chart.yaml`; `make check-version` следит, чтобы они совпадали).
2. Влейте PR, затем `git tag vX.Y.Z && git push origin vX.Y.Z` с `main`.
3. Проверьте результат так же, как у пробного выпуска; `latest` и `X.Y` теперь указывают на новый образ.

## Лицензии при выпуске

`THIRD-PARTY-LICENSES.md` (то, что входит в поставку, и лицензии) создаёт `make third-party-licenses`; `make check-licenses` (а значит, и CI) падает, если файл устарел или появилась несовместимая лицензия. Образ и архив несут LICENSE, NOTICE, этот список и текст лицензии шрифта Golos Text (SIL OFL 1.1, `licenses/`).

## Защита ветки `main` (рекомендация для владельца, VIN-282)

Настройки репозитория агенты не меняют: это список для владельца. Settings → Branches → правило для `main` (или Rulesets):

- **Require a pull request before merging**; одно одобрение, если есть второй человек; **Dismiss stale approvals**.
- **Require status checks to pass**, **Require branches to be up to date**, и в списке обязательных проверок — **только `CI result`** (задание `gate` в `ci.yml`). Оно падает, если любое из заданий CI упало, отменено или не запускалось. Обязательную проверку, которую «пропустили», GitHub считает пройденной; `CI result` превращает «не запустилось» в красный. Если добавлять отдельные проверки, то ещё `CodeQL` (оба языка).
- **Require conversation resolution**, **Require linear history** (squash-слияние, как и принято).
- **Block force pushes** и **Restrict deletions** для `main`; **Require signed commits** — по желанию, когда у всех настроены подписи.
- Теги `v*` — отдельное правило: создавать и удалять только владелец (**Restrict creations** / **Restrict deletions**); релиз и так допускается только с `main` ([допуск](#что-делает-рабочий-процесс)).
- Среда `release` (Settings → Environments), если выпуск подписывается через OIDC: **Required reviewers** — владелец.
- В Settings → Actions → General: **Workflow permissions — Read repository contents**, «Allow GitHub Actions to create and approve pull requests» выключено; **Require approval for all outside collaborators**.
- Security → включить **Dependabot alerts**, **Secret scanning** и **Push protection**.

Недельный OpenSSF Scorecard (`scorecard.yml`) показывает, чего из этого не хватает; результат — во вкладке Security и в сводке задания, на слияние он не влияет.

## Что проверяет CI, кроме `make check`

Подробности и пороги — [testing.md](testing.md). Коротко: покрытие с «храповиком» и отчёт о числе тестов (`coverage`), сквозная проверка «все задания прошли» (`CI result`), закрепление действий и образов (`make check-pins`), структурный отчёт NuGet (падает и тогда, когда источник уязвимостей не ответил), еженедельно — мутационное тестирование ядра, Scorecard, а по запросу и раз в неделю — Schemathesis и ZAP.
