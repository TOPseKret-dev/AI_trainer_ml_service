# Развёртывание C#-сервиса с прямым OpenAI

## Подготовка

Целевая платформа образа — Linux amd64. Нужен Docker Engine с Compose v2.
Для сборки требуются MCR, Docker Hub, Ubuntu и PyPI для зафиксированного
архива WebRTC VAD. Для скачивания образа нужен GHCR. Приложение выполняет
исходящие HTTPS-вызовы к `api.openai.com` и, при использовании ASR, к
`api.groq.com`. База данных и Redis находятся на стороне Core.

| Вариант | Compose project по умолчанию | Порт на хосте | Сеть standalone |
| --- | --- | --- | --- |
| C# OpenAI | `intersim-ml-csharp-openai` | `127.0.0.1:8002` | `intersim-ml-csharp-openai` |
| C# OpenRouter | Конфигурация ветки `rewrite/csharp-ml-service` | Обычно `127.0.0.1:8001` | Определяется её Compose |

Внутренний порт у обоих вариантов — `8001`. Для отдельного стенда задавайте
проект, порт и сеть явно, особенно при запуске нескольких контейнеров на одном
хосте. Сервисное имя `ml-service` принадлежит конкретной выбранной сети.

## Запуск опубликованного образа

Ветка с кодом называется `rewrite/csharp-openai` в обоих репозиториях.
Для постоянного окружения используйте неизменяемый digest из сведений о
публикации GitHub Actions. Тег `csharp-openai` указывает на последнюю сборку,
прошедшую проверки в соответствующем репозитории. Тег
`csharp-openai-<12 символов SHA>` привязывает сборку к коммиту.

| Источник | Образ |
| --- | --- |
| Организация | `ghcr.io/intersim-org/intersim-ml:csharp-openai` |
| Личное зеркало | `ghcr.io/topsekret-dev/ai_trainer_ml_service:csharp-openai` |

Скопируйте пример и заполните настройки редактором. В существующем рабочем
окружении сохраните старый env-файл отдельно, чтобы его можно было использовать
при откате.

```bash
umask 077
cp -n .env.example .env
chmod 600 .env
```

Пример минимальных настроек `.env`

```dotenv
ML_IMAGE=ghcr.io/intersim-org/intersim-ml:csharp-openai
OPENAI_API_KEY=
ASR_GROQ_API_KEY=
ML_HOST_PORT=8002
```

Заполните `OPENAI_API_KEY` реальным ключом проекта OpenAI с доступом к моделям
`gpt-6.2-sol` и `gpt-6-luna`. Groq включается отдельным ключом. Для приватного
GHCR войдите с учётной записью, у которой есть право чтения пакета. Для
неинтерактивной работы передайте токен реестра через стандартный ввод
`docker login ghcr.io --username <user> --password-stdin`. Ключ OpenAI
используется приложением, а токен GHCR используется Docker.

```bash
docker compose config --quiet
docker compose pull ml-service
docker compose up -d --no-build --wait --wait-timeout 120 ml-service
python3 scripts/smoke.py --base-url http://127.0.0.1:8002
```

При временной диагностике без inference можно запустить Compose с фиктивным
`OPENAI_API_KEY=ci-placeholder-no-inference`. Этот режим подходит для
`/health/ready` и штатного smoke. Обработка реального интервью или генерации
при таком ключе вернёт ошибку авторизации.

## Локальная сборка

При локальной сборке выберите отдельный тег, например
`ML_IMAGE=intersim-ml:csharp-openai-local`. Dockerfile собирает проект
`src/InterSim.Ml` с lock-файлом NuGet, компилирует WebRTC VAD из проверенного
по SHA-256 исходного архива и копирует сборку и библиотеку в runtime-образ.
FFmpeg и ffprobe устанавливаются в финальном слое. Процесс работает от
`1000:1000`. В CI финальный образ собирается для `linux/amd64`.

```bash
docker compose build --pull ml-service
docker compose up -d --no-build --wait --wait-timeout 120 ml-service
python3 scripts/smoke.py --base-url http://127.0.0.1:8002
```

## Подключение к Core

Узнайте сеть работающего контейнера Core и запишите её в `INTERSIM_NETWORK`.
Она должна существовать до запуска ML. Override объявляет её внешней.

```bash
docker inspect intersim_backend --format '{{range $name, $value := .NetworkSettings.Networks}}{{println $name}}{{end}}'
docker compose -f compose.yaml -f compose.intersim.yaml config --quiet
docker compose -f compose.yaml -f compose.intersim.yaml pull ml-service
docker compose -f compose.yaml -f compose.intersim.yaml up -d --no-build --wait --wait-timeout 120 ml-service
docker compose -f compose.yaml -f compose.intersim.yaml ps
```

В Core задайте `MlService__BaseUrl=http://ml-service:8001/` в соответствии с
его конфигурацией. Проверяйте Docker DNS из сети Core. Порт хоста 8002
предназначен для диагностики и отдельного запуска, он не участвует в обращениях
контейнеров внутри сети. Используйте тот же набор `-f` при просмотре логов,
обновлении и остановке. [Контракт и настройки Core](integration.md)

## Переменные окружения

Compose подставляет значения из оболочки и выбранного `.env`, а затем
передаёт в процесс только переменные из `environment`. Для запуска через
`dotnet run` значения передаёт оболочка. Локальный C#-процесс читает окружение.

| Переменная | По умолчанию | Назначение |
| --- | --- | --- |
| `OPENAI_API_KEY` | Обязательна для Compose | Ключ Responses API для Interviewer и Evaluator. Так же используется QGen при пустом `QUESTIONGEN_API_KEY`. |
| `OPENAI_BASE_URL` | `https://api.openai.com/v1` | Базовый URL Responses API. Приложение добавляет `/responses`. Общий для Interviewer, Evaluator и QGen. |
| `OPENAI_MODEL` | `gpt-6.2-sol` | Профиль Interviewer и Evaluator из демо. Конфигурация принимает указанную модель. Модели QGen задаются своей политикой. |
| `OPENAI_REASONING_EFFORT` | `low` | `low`, `medium` или `high` для Interviewer и Evaluator. QGen использует `low`. |
| `OPENAI_INTERVIEWER_MAX_OUTPUT_TOKENS` | `4096` | Диапазон 256–128000 для ответа и reasoning Interviewer. |
| `OPENAI_EVALUATOR_MAX_OUTPUT_TOKENS` | `12288` | Диапазон 512–128000 для ответа и reasoning Evaluator. |
| `OPENAI_TIMEOUT_SECONDS` | `55` | Таймаут отдельного запроса провайдеру в пределах общего бюджета MI-007. |
| `LLM_REQUEST_TIMEOUT_SECONDS` | `55` | Общий бюджет Interviewer/Evaluator. Клиентский `deadline_at` может сократить его. |
| `ASR_GROQ_API_KEY` | Пусто | Ключ прямого ASR в Groq. |
| `QUESTIONGEN_API_KEY` | Пусто | Отдельный OpenAI-ключ генератора. Резервный ключ — `OPENAI_API_KEY`. |
| `QUESTIONGEN_STATE_DIR` | `/var/lib/intersim/question-generation` в контейнере | Приватный постоянный том. При локальном запуске C# по умолчанию `artifacts/question-generation`. |
| `QUESTIONGEN_MAX_CONCURRENT` | `1` | От 1 до 8 генераций на каталог одного хоста. |
| `QUESTIONGEN_POLICY__MAX_COST_USD` | `1.0` | Бюджет одного задания с резервами неопределённых затрат, больше 0 и до 10 USD. |
| `QUESTIONGEN_POLICY__DEADLINE_SECONDS` | `900` | Лимит задания от первой обработки, больше 0 и до 3600 с. |
| `QUESTIONGEN_POLICY__CALL_TIMEOUT_SECONDS` | `90` | Таймаут отдельного OpenAI-вызова QGen, больше 0 и до 300 с. |
| `QUESTIONGEN_POLICY__PLANNER_TOKENS` | `8192` | Выходной предел плана, 1000–16384. |
| `QUESTIONGEN_POLICY__WRITER_TOKENS` | `12288` | Выходной предел черновика или правки, 1000–24576. |
| `QUESTIONGEN_POLICY__REVIEWER_TOKENS` | `8192` | Выходной предел ревью и дедупликации, 1000–16384. |
| `ML_IMAGE` | `intersim-ml:csharp-openai-local` | Локальный тег или опубликованный образ. |
| `ML_HOST_PORT` | `8002` | Loopback-порт Docker-хоста, внутренний порт 8001. |
| `ML_NETWORK_NAME` | `intersim-ml-csharp-openai` | Сеть standalone Compose. |
| `INTERSIM_NETWORK` | Задаёт оператор | Внешняя сеть Core в override. |
| `ML_CONCURRENCY` | `32` | Лимит конкурентных HTTP-запросов контейнера. Перегрузка даёт 503. Лимиты ASR и QGen действуют дополнительно. |
| `ML_LOG_LEVEL` | `info` | Минимальный уровень логирования. |
| `ML_CPUS` | `1.0` | Лимит CPU контейнера. |
| `ML_MEMORY_LIMIT` | `512m` | Лимит памяти контейнера. |
| `ML_TMPFS_SIZE` | `128m` | Размер временного `/tmp` для ASR и runtime. |
| `ML_SHUTDOWN_TIMEOUT_SECONDS` | `60` | Время ожидания завершения запросов ASP.NET Core. |
| `ML_STOP_GRACE_PERIOD` | `75s` | Время Docker до принудительной остановки. |

Другие поля QGen можно передать процессу через nested environment. При
развёртывании через Compose явно добавляйте их в `environment` своего override.
При изменении моделей, лимитов и ставок проверьте доступность OpenAI и
совместимость политики с журналом. [Модели и бюджет QGen](question-generation.md#серверные-настройки-и-docker)

## Готовность и платный canary

`/health/live` проверяет запущенный HTTP-процесс. `/health/ready` проверяет
присутствие OpenAI-ключа. Для проверки доступа к модели, квоты и валидности
структурированного вывода выполните небольшой прикладной canary с искусственным
диалогом. Примеры API используют порт 8001, для standalone Compose замените его
на фактический `ML_HOST_PORT`. [Примеры Interviewer и Evaluator](api.md)

Для QGen задайте тестовому экземпляру предел `QUESTIONGEN_POLICY__MAX_COST_USD=0.35`
и `QUESTIONGEN_POLICY__DEADLINE_SECONDS=180`. В отдельном томе отправьте один
черновик, проверьте `status=completed` и повторите тот же JSON с тем же UUID.
Результат при повторе должен совпасть, включая стоимость и идентификатор
черновика. Для ASR отправьте короткий согласованный WebM/Opus на рабочий маршрут
с ключом Groq. [Пример QGen](../examples/question_generation/request.json) · [Пример ASR](asr.md)

```bash
docker compose logs --tail 100 ml-service
docker compose ps
docker stats --no-stream
```

| Симптом | Проверка |
| --- | --- |
| Compose требует `OPENAI_API_KEY` | Проверьте выбранный env-файл и переменные оболочки. Используйте `config --quiet`, чтобы не выводить секреты. |
| `ML_PROVIDER_AUTH_ERROR` | Ключ, проект и доступ к модели OpenAI. |
| `ML_PROVIDER_QUOTA_EXCEEDED` | Баланс или лимит проекта OpenAI. Замена модели не меняет квоту проекта. |
| `ML_RATE_LIMITED` | Кратковременный лимит, `Retry-After` и правила повтора Core. |
| `ML_OUTPUT_TRUNCATED` | Бюджет выходных токенов, reasoning effort и общий дедлайн. |
| `ML_SCHEMA_ERROR` | Логи версии промпта, число попыток и код валидации. Модельный ответ целиком в логах не нужен. |
| `QGEN_IDEMPOTENCY_CONFLICT` | UUID уже связан с другим payload, материалами или политикой. Сопоставьте версию сервиса и том. |
| `QGEN_STORAGE_UNAVAILABLE` | Том должен быть доступен UID 1000, каталог приватный. |
| `ASR_NOT_CONFIGURED` | Секрет Groq и наличие FFmpeg/VAD в образе. |
| Core не видит `ml-service` | Сеть Core, Docker DNS и отсутствие конфликта адресов. |

## Переключение с OpenRouter и откат

1. Зафиксируйте digest текущего OpenRouter-образа, Compose project, конфигурацию
   Core, адрес сети и имя тома QGen. Запишите активные UUID генерации.
2. В standalone-проекте OpenAI проверьте контейнер, обе операции MI-007, QGen и
   при необходимости ASR. Для параллельного прогона держите разные проекты,
   тома, сети и host ports. На общей сети Core должен видеть только один
   экземпляр по имени `ml-service`.
3. Остановите поступление новых QGen jobs на старый сервис и дождитесь завершения
   активных. Сохраните прежний том для replay и отката. Используйте отдельный
   том для OpenAI. В нём будут иные модельные политики и отпечатки запросов.
4. Переключите Core на проверенный OpenAI-образ. При обновлении на той же сети
   сначала остановите старого владельца DNS-имени. Проверьте через Core
   успешный ответ и безопасную ошибку каждого включённого маршрута.
5. Если нужен откат, приостановите новые QGen jobs, доведите активные задания
   OpenAI до терминального состояния, сохраните его том и верните прежний
   digest, настройки и том OpenRouter. Повтор незавершённого задания выполняйте
   тем же payload, UUID и версией провайдера, которые создали его журнал.

Обычный `docker compose down` сохраняет named volume. Для штатного обновления
`docker compose up -d --no-build --wait` пересоздаёт контейнер с новыми
переменными. Удаление тома устраняет историю идемпотентности и может привести
к повторной оплате при новом запросе с прежним UUID.

## Ресурсы и эксплуатация

Профиль по умолчанию использует один процесс, read-only root filesystem,
приватный постоянный том генератора, tmpfs и ограничение PID. ASR резервирует
32 MiB на uploads и держит 4 активных слота. Лимиты ASR локальны процессу.
QGen использует Linux flock, поэтому том рассчитан на общий локальный диск одного
хоста. Масштабирование на несколько хостов требует отдельной координации
состояния. При остановке длинный вызов QGen может превысить 60-секундный grace
период .NET. Дренирование и сохранённый checkpoint защищают от потери работы.
[Правила QGen](question-generation.md#выполнение-и-идемпотентность) · [Лимиты ASR](asr.md#execution-and-limits)
