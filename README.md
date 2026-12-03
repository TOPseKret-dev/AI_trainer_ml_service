# InterSim ML Service — C# и OpenAI Responses API

Ветка `rewrite/csharp-openai` содержит реализацию на ASP.NET Core (.NET 10).
Core Backend обращается к сервису по прежнему внутреннему адресу
`http://ml-service:8001`. Для standalone-запуска Compose публикует порт
`127.0.0.1:8002`. HTTP-контракты MI-007, генерации вопросов и ASR версионируются
независимо от провайдера.

| Функция | Маршрут | Провайдер |
| --- | --- | --- |
| Interviewer | `POST /api/v1/interviewer` | OpenAI Responses API, `gpt-6.2-sol` |
| Evaluator | `POST /api/v1/evaluator` | OpenAI Responses API, `gpt-6.2-sol` |
| Генерация черновиков | `POST /api/v1/question-generation` | OpenAI Responses API, `gpt-6.2-sol` для плана и проверки, `gpt-6-luna` для черновика и правок |
| ASR | `POST /api/v1/transcriptions` | Groq Whisper после проверки WebM/Opus через FFmpeg и WebRTC VAD |
| Legacy-банк | `POST /api/v1/question-bank/generate` | Локальная совместимая заглушка `[STUB]` |
| Диагностика | `GET /health`, `/health/live`, `/health/ready`, `/openapi.json` | Локально |

## Быстрый запуск из GHCR

Нужны Linux amd64, Docker Engine, Docker Compose v2 и доступ к образу. Первый
запуск выполняется из нового checkout. Для развёртывания закрепляйте
`csharp-openai-<12 символов SHA>` или digest из отчёта публикации.

| Репозиторий | Тег последней проверенной сборки |
| --- | --- |
| `intersim-org/intersim-ml` | `ghcr.io/intersim-org/intersim-ml:csharp-openai` |
| `TOPseKret-dev/AI_trainer_ml_service` | `ghcr.io/topsekret-dev/ai_trainer_ml_service:csharp-openai` |

1. Скопируйте `.env.example` в `.env` и установите права `0600`.
2. Заполните `OPENAI_API_KEY`. Для ASR заполните `ASR_GROQ_API_KEY`. Выберите
   `ML_IMAGE` из таблицы или закрепите конкретный digest. Для приватного пакета
   выполните вход в GHCR с учётной записью, которой доступно чтение пакета.
3. Проверьте конфигурацию, скачайте и запустите образ.

```bash
docker compose config --quiet
docker compose pull ml-service
docker compose up -d --no-build --wait --wait-timeout 120 ml-service
python3 scripts/smoke.py --base-url http://127.0.0.1:8002
```

Swagger доступен на `http://127.0.0.1:8002/docs`. Smoke использует
детерминированные HTTP-сценарии без платных запросов к провайдерам.

Для локальной сборки укажите `ML_IMAGE=intersim-ml:csharp-openai-local` и
выполните `docker compose up -d --build --wait --wait-timeout 120`. В final
image входят .NET runtime, FFmpeg и нативный WebRTC VAD. Python в репозитории
служит эталоном для проверок совместимости с демо-веткой.

## Документация

- [Развёртывание, все настройки, smoke, переключение и откат](docs/deployment.md).
- [OpenAI Responses API, формирование запросов, разбор ответов и ошибки](docs/openai-responses.md).
- [Интеграция Core, таймауты, DTO и политика повторов](docs/integration.md).
- [Публичный HTTP API и шесть контрактных JSON Schema](docs/api.md).
- [Генерация вопросов, стоимость, идемпотентность и журнал](docs/question-generation.md).
- [ASR, multipart, проверка речи и отдельный ключ Groq](docs/asr.md).
- [Разработка, тесты, совместимость и публикация в оба GHCR](docs/development.md).
- [Происхождение материалов и каталога компетенций](docs/reference/README.md).

Интеграция с работающим Core требует обоих Compose-файлов и его фактической
сети в `INTERSIM_NETWORK`. Если на этой сети уже есть `ml-service`, для
параллельного запуска используйте отдельную сеть или отдельный DNS-адрес
и отдельную конфигурацию Core. Порядок переноса заданий и переключения
приведён в [инструкции развёртывания](docs/deployment.md#переключение-с-openrouter-и-откат).
