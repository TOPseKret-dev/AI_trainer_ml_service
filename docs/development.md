# Разработка и проверка C# OpenAI

## Размещение двух реализаций

`src/InterSim.Ml` — production-исполняемый файл ASP.NET Core.
`app/` и `tests/` — Python-эталон OpenAI-демо, используемый для проверки
протокола и совместимости журнала. Dockerfile собирает и запускает .NET.
Инструменты тестирования и документация остаются за пределами runtime image.

| Модуль | Назначение |
| --- | --- |
| `Program.cs` и `Routes.cs` | Kestrel, health, сопоставление маршрутов, middleware лимитов, OpenAPI |
| `Settings.cs` | Привязка переменных процесса, проверка профиля, lazy-конфигурация QGen |
| `OpenAiResponses.cs` | Общая упаковка Responses API, сбор финального текста, маппинг безопасных ошибок |
| `InterviewRuntime.cs` | MI-007, дедлайн, учет физических попыток, repair и доменная проверка |
| `QuestionGeneration.cs` | Этапы плана, автора, ревью, дедупликации, расчёт бюджета и интеграция транспорта |
| `QuestionContracts.cs` и `QuestionJournal.cs` | Валидация, снимки данных, UUIDv5, state fingerprint и файловые блокировки |
| `Transcription.cs` | Два ограничения допуска, WebM/Opus, native VAD, multipart Groq |
| `Assets/` и `scripts/export_dotnet_contracts.py` | Снимки промптов, provider schema, OpenAPI и поставляемых страниц справки |

## Сборка и запуск на рабочей машине

Нужны Linux, .NET SDK 10, Python 3.12 для проверки эталона и, для запуска с
аудио, FFmpeg/ffprobe и компилятор C. Для ASR-тестов нужна сборка FFmpeg
с фильтром `flite` и кодеком Opus.

```bash
dotnet restore src/InterSim.Ml --locked-mode
dotnet build src/InterSim.Ml --no-restore
sh scripts/build-vad.sh src/InterSim.Ml/bin/Debug/net10.0
OPENAI_API_KEY=ci-placeholder-no-inference dotnet run --project src/InterSim.Ml --no-build
```

Сценарий с тестовым значением ключа работает через
`http://127.0.0.1:8001` и подходит для бесплатных проверок. Используйте
`OPENAI_API_KEY` из защищённого окружения только для явного платного canary.
Для OpenAI-ветки Python `pytest -m integration` выполняет платные тесты через
Python-эталон. Сборку C# проверяйте теми же payload через HTTP запущенного
.NET-экземпляра.

## Эталонные и сравнительные тесты

```bash
python3.12 -m venv .venv
.venv/bin/python -m pip install --require-hashes -r requirements-dev.lock
.venv/bin/python -m app.contracts --check
.venv/bin/ruff check .
.venv/bin/ruff format --check .
.venv/bin/python -m pytest
.venv/bin/python -m pytest compat_tests -o addopts= -q
```

Два набора независимы. Первый проверяет Python-эталон и по умолчанию
исключает метку `integration`. Второй запускает Python ASGI и C# Kestrel на
разных loopback-портах. Оба получают ответы одного типа от локальных заглушек
OpenAI и Groq. Проверяются точные исходящие payload, ошибки, заголовки,
`null` и 0 в meta, настоящее multipart-аудио, перегрузка, отмена и запись
журнала. Проверки завершённых и прерванных заданий используют один каталог
по очереди в Python и C# для проверки replay между реализациями.

| Переменная тестов | Назначение |
| --- | --- |
| `ML_TEST_DOTNET` | Явный путь к `dotnet`. По умолчанию используется `PATH` |
| `ML_TEST_DLL` | Путь к сборке C#. По умолчанию Debug `net10.0` |
| `ML_TEST_IMAGE` | Если задана, C# запускается из указанного Docker-образа |

Чтобы проверить release image в условиях, близких к deployment, используйте:

```bash
docker build --platform linux/amd64 -t intersim-ml:csharp-openai-ci .
ML_TEST_IMAGE=intersim-ml:csharp-openai-ci .venv/bin/python -m pytest compat_tests -o addopts= -q
```

Контейнеры тестов запускаются изолированно по порту и каталогу. На Linux
их тестовый UID совпадает с текущим пользователем, чтобы Python и контейнерный
C# могли по очереди проверять один private volume. Production UID 1000 отдельно
проверяется на штатном Compose.

## Обновление снимков и схем

Публичный OpenAPI поставляется снимком эталона. Изменения промптов, модели
provider-формата и поведения валидаторов проверяйте дифференциальными тестами.
Изменение публичных DTO согласовывайте с Core.

```bash
.venv/bin/python -m app.contracts --check
.venv/bin/python -m scripts.export_dotnet_contracts
git diff -- src/InterSim.Ml/Assets
```

Снимок `interview.json` содержит отдельные полные схемы и проекции для OpenAI.
`questiongen.json` включает модельные политики и те же два представления
структурированных схем. Python-экспорт делает проекцию один раз по правилам
демо и позволяет контролировать изменения в ревью. Точный JSON внутренних
запросов участвует в хешировании журнала QGen.

## Полная CI-сборка и публикация

`.github/workflows/ci.yml` запускается на push в `rewrite/csharp-openai`.
В обоих репозиториях сначала выполняются Python lint, проверка шести схем,
эталонные тесты и сравнение снимков. Следующие шаги собирают Docker image,
запускают Compose, проверяют health и Docker DNS, non-root, read-only
filesystem, VAD, приватный том и HTTP-паритет всех маршрутов.

Публикация выполняется после проверок. Workflow собирает образ из
`git archive` того же SHA, маркирует OCI revision, публикует версионный
тег, проверяет registry digest и скачивает образ по digest. На скачанном
образе запускается Compose smoke. Тег канала `csharp-openai` обновляется
после успешной проверки скачанного образа. В итогах workflow указаны тег,
канал и digest.

| Git-источник | GHCR пакет |
| --- | --- |
| `intersim-org/intersim-ml` | `ghcr.io/intersim-org/intersim-ml` |
| `TOPseKret-dev/AI_trainer_ml_service` | `ghcr.io/topsekret-dev/ai_trainer_ml_service` |

У каждого workflow свой `GITHUB_TOKEN` с правом записи в пакет своего
репозитория только в задаче публикации. Реестры собирают собственные digest,
поскольку OCI source label у каждого репозитория свой. Сверяйте метку revision
с одним и тем же Git SHA.

## Живые проверки

Рабочий ключ OpenAI и сетевой доступ обязательны для платных canary.
Для короткой проверки запускайте Interviewer на одном синтетическом ответе,
переход `complete` по явному отказу кандидата и Evaluator на рубрике с
дословной цитатой. Для QGen используйте отдельное тестовое задание с одним
черновиком, budget `0.35` и deadline `180`. Вторая отправка с тем же payload
и UUID проверяет возврат записанного результата. Живой Groq требует отдельный
ключ и валидный тестовый WebM/Opus. [Эксплуатационный canary](deployment.md#готовность-и-платный-canary) · [HTTP-примеры](api.md)
