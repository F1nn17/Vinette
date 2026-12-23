# Состояние CI ветки main

Файл пишет рабочий процесс [ci-evidence.yml](../.github/workflows/ci-evidence.yml) раз в неделю; руками не править. Как проверить архив с отчётами — [releasing.md](releasing.md#доказательства-ci).

- Дата сбора (UTC): 2026-12-23
- Коммит: `7612adc30acf1dbaa49e367d64776db79059b572`
- Итог обязательных проверок и порогов: выполнены

| Рабочий процесс | Результат | Запуск |
| --- | --- | --- |
| ci.yml | success | [7612adc](https://github.com/F1nn17/Vinette/actions/runs/51359430473) |
| codeql.yml | success | [7612adc](https://github.com/F1nn17/Vinette/actions/runs/51359430168) |
| mutation.yml | success | [7612adc](https://github.com/F1nn17/Vinette/actions/runs/51359511057) |
| api-fuzz.yml | success | [dd9e438](https://github.com/F1nn17/Vinette/actions/runs/51320645414) |
| dr-drill.yml | success | [dd9e438](https://github.com/F1nn17/Vinette/actions/runs/51291723543) |
| scorecard.yml | success | [7612adc](https://github.com/F1nn17/Vinette/actions/runs/51359430312) |
| fuzz.yml | success | [dd9e438](https://github.com/F1nn17/Vinette/actions/runs/51313631856) |
| long-tests.yml | success | [dd9e438](https://github.com/F1nn17/Vinette/actions/runs/51290968831) |

## Не проверено

- api-fuzz.yml: the latest run on main is of an earlier commit, dd9e438
- dr-drill.yml: the latest run on main is of an earlier commit, dd9e438
- fuzz.yml: the latest run on main is of an earlier commit, dd9e438
- long-tests.yml: the latest run on main is of an earlier commit, dd9e438
