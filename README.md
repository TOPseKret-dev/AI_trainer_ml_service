# InterSim ML Service

Внутренний HTTP-сервис InterSim на C# и ASP.NET Core (.NET 10).
Core Backend передаёт контекст вопроса и диалог; ML возвращает уточнение или оценку.
Interviewer/Evaluator реализуют согласованный контракт v2 / MI-007: обязательная
meta на успехе, 17 кодов ошибок, deadline_at и максимум один semantic repair.
Interviewer/Evaluator по умолчанию используют Qwen3.5‑27B через OpenRouter /
DeepInfra FP8, как на демо: режим `json_object` со схемой в инструкции
и полной проверкой результата в сервисе.
[Устройство генерации и результаты сравнения](docs/development.md).

| Функция | Состояние |
| --- | --- |
| Interviewer | OpenRouter, решение `follow_up / complete` |
| Evaluator | OpenRouter, оценка по anchors и проверка evidence |
| Transcription | Groq Whisper large-v3-turbo, WebM/Opus |
| Question generation | OpenRouter, автономная генерация, независимый review, черновики и журнал восстановления |
| Legacy question-bank endpoint | Детерминированная заглушка `[STUB]`, прежний формат сохранён |

Историю, авторизацию, публикацию вопросов и итоговый взвешенный score ведёт Core Backend.
Evaluator возвращает разбор одного основного вопроса с его уточнениями.
Отдельного API для общего LLM-резюме всей тренировки в этой версии нет.

## Запуск в Docker

Нужны Docker Engine и плагин Docker Compose >= 2.20. Из нового клона:

```bash
cp .env.example .env
chmod 600 .env
```

Заполните `OPENROUTER_API_KEY` в `.env`, затем:

```bash
docker compose config --quiet
docker compose up -d --build --wait --wait-timeout 120
curl --fail http://127.0.0.1:8001/health/ready
python3 scripts/smoke.py
```

Сервис доступен на сервере по `127.0.0.1:8001`; порт не публикуется на внешнем
интерфейсе. Swagger: `http://127.0.0.1:8001/docs`.
Образ не содержит `.env`, тесты, Git, IDE-файлы или исходные документы.

## Запуск готового C#-образа

GitHub Actions публикует образ для Linux amd64 после проверок ветки
`rewrite/csharp-ml-service`. Используйте `ghcr.io/intersim-org/intersim-ml:csharp`
для последней проверенной сборки этой ветки. Для фиксированного развёртывания
возьмите тег `csharp-<12 символов SHA>` или digest из отчёта GitHub Actions.

После настройки `.env` и входа в GHCR с доступом к пакету:

```bash
export ML_IMAGE=ghcr.io/intersim-org/intersim-ml:csharp
docker compose pull ml-service
docker compose up -d --no-build --wait --wait-timeout 120
python3 scripts/smoke.py
```

При подключении к сети Core передавайте `-f compose.yaml -f compose.intersim.yaml`
обеим командам Compose и задайте `INTERSIM_NETWORK`. Для ASR заполните
`ASR_GROQ_API_KEY` в `.env`.

## Подключение к InterSim

Контейнерное имя сервиса и DNS: `ml-service`, внутренний порт: `8001`.
Для подключения к уже работающей сети Core Backend задайте её настоящее имя
в `INTERSIM_NETWORK` и используйте оба Compose-файла:

```bash
docker compose -f compose.yaml -f compose.intersim.yaml up -d --build --wait
```

[Интеграция с Core Backend](docs/integration.md) содержит определение имени сети,
проверку DNS, рабочие маршруты и пример настройки HTTP-клиента.
Core должен использовать DTO, ошибки и метаданные согласованного контракта v2.

## Документация

- [Развёртывание, настройки, обновление и откат](docs/deployment.md).
- [HTTP API и примеры запросов](docs/api.md).
- [Контракт генерации вопросов для Backend, примеры и эксплуатация](docs/question-generation.md).
- Канонические JSON Schema v2: `interviewer_input.schema.json`,
  `interviewer_output.schema.json`, `evaluator_input.schema.json`, `evaluator_output.schema.json`.
- [Связь с другими сервисами и расхождения общих документов](docs/integration.md).
- [Разработка, тесты и обновление lock-файлов](docs/development.md).
- [Исходные материалы и их происхождение](docs/reference/README.md).

## Проверки

```bash
dotnet build src/InterSim.Ml
sh scripts/build-vad.sh src/InterSim.Ml/bin/Debug/net10.0
.venv/bin/python -m pytest
.venv/bin/python -m pytest compat_tests -o addopts= -q
```

Первый набор Python-тестов проверяет сохранённую эталонную реализацию. Второй
сравнивает её с C# по HTTP, включая запросы к подменным OpenRouter/Groq, отмену и
восстановление журналов. С переменной `ML_TEST_IMAGE` тот же набор проверяет готовый
Docker-образ. [Настройка окружения и запуск](docs/development.md#разработка-на-c).

## ASR

Groq transcription setup and contract: [docs/asr.md](docs/asr.md).

## Генерация вопросов

`POST /api/v1/question-generation` принимает стабильный UUID, область, минимальный
грейд и компактный контекст банка. Возвращает reviewed drafts, отдельные отклонённые
кандидаты, предупреждения и стоимость. Core отвечает за административный job,
добавление в БЗ и публикацию. У генератора отдельные модели и бюджет до 900 с;
штатные 55 с Interviewer/Evaluator не меняются. Compose сохраняет приватный журнал
в named volume. [Полный контракт для бэкендера](docs/question-generation.md).
