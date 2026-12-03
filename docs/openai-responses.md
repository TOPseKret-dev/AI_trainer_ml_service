# Транспорт OpenAI Responses API

## Профиль ветки

C#-ветка `rewrite/csharp-openai` воспроизводит транспорт Python-демо
`demo/openai-gpt-6-2-sol` на коммите `155c75a8730f`. Core по-прежнему обращается
к ML по HTTP. У ML один исходящий API для текста,
`POST https://api.openai.com/v1/responses`. ASR обращается к Groq, а legacy-банк
строит заглушку из локальных данных. [Эталон демо](https://github.com/intersim-org/intersim-ml/tree/155c75a8730f) · [Responses API](https://developers.openai.com/api/reference/resources/responses/methods/create)

| Операция | Модель | Настройки по умолчанию |
| --- | --- | --- |
| Interviewer | `gpt-6.2-sol` | 4096 выходных токенов, reasoning `low`, общий бюджет до 55 с |
| Evaluator | `gpt-6.2-sol` | 12288 выходных токенов, reasoning `low`, общий бюджет до 55 с |
| QGen plan | `gpt-6.2-sol` | 8192 выходных токенов |
| QGen writer и fallback writer | `gpt-6-luna` | 12288 выходных токенов |
| QGen review и distinct | `gpt-6.2-sol` | 8192 выходных токенов |

Предел выхода включает reasoning. У MI-007 предел отдельного вызова
определяет `OPENAI_TIMEOUT_SECONDS`, его может сократить остаток общего
request budget. У генератора собственные дедлайн, предел одного вызова,
бюджет USD и серверные лимиты попыток. [Модель Sol](https://developers.openai.com/api/docs/models/gpt-6.2-sol) · [Конфигурация MLS](deployment.md#переменные-окружения)

## Формирование запроса

`OpenAiResponses.Payload` формирует общий для Interviewer, Evaluator и QGen
формат. В `HttpClient` передаётся `Authorization: Bearer …`, JSON
`Content-Type: application/json` и отмена текущей операции.

| Поле Responses API | Значение и происхождение |
| --- | --- |
| `model` | Модель выбранной операции или этапа |
| `input` | Упорядоченный массив сообщений |
| `store` | `false` для каждого вызова |
| `service_tier` | `default` |
| `reasoning.effort` | `OPENAI_REASONING_EFFORT` для MI-007, `low` для QGen |
| `max_output_tokens` | Лимит операции или этапа из серверных настроек |
| `text.format.type` | `json_schema` |
| `text.format.name` | Имя внутренней модели ответа |
| `text.format.strict` | `true` |
| `text.format.schema` | Спроецированная схема OpenAI |

Промпты и серверная конфигурация передаются отдельными сообщениями
`developer`. Роль `candidate` становится `user`, а реплика `interviewer` —
`assistant`. Interviewer получает описания критериев, Evaluator получает
также anchors и эталон. Содержимое диалога встраивается как сообщения
соответствующих ролей. В QGen описание стадии — `developer`, а контекст
задачи — JSON в отдельном `user`-сообщении. Запрос синхронный и одноразовый,
без Conversation ID, автоматического транспорта retry и обращения к tools.
[Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs)

### Схемы OpenAI и валидация ML

Снимки хранят два представления схемы. Схема для отправки в OpenAI закрепляет
`required` и `additionalProperties: false` у вложенных объектов и оставляет
поддерживаемые Structured Outputs ключи. Полная исходная модель дополнительно
проверяется в C#. У Interviewer проверяется согласованность `action` и
`message`. У Evaluator проверяются набор критериев, баллы, статусы и дословные
цитаты. У QGen проверяются грейды, рубрика, независимая рецензия и дубли.
Файлы `*_input.schema.json` и `*_output.schema.json` описывают внешний HTTP
контракт и версионируются отдельно.

## Разбор ответа провайдера

1. Сервис сначала читает HTTP-статус и, когда доступно, машинное поле `error`.
2. У ответа с `status=completed` проверяются элементы `output`. Элементы
   `reasoning` пропускаются. Текст `phase=commentary` также пропускается.
   Части `output_text` от завершённого `assistant` собираются в исходном
   порядке. Явный `refusal` прекращает генерацию.
3. При `status=incomplete` причина `max_output_tokens` означает усечение,
   `content_filter` означает отказ. Неожиданные типы элементов, незавершённое
   сообщение или отсутствие нужного envelope дают ошибку формата провайдера.
4. Финальный текст разбирается как JSON и проверяется моделью предметной
   области. У MI-007 ошибки `ML_EMPTY_RESPONSE`, `ML_OUTPUT_TRUNCATED` и
   `ML_SCHEMA_ERROR` допускают одну новую попытку с корректирующим сообщением
   `developer` и остатком исходного дедлайна.

| Сигнал OpenAI | Ответ MI-007 | Правило |
| --- | --- | --- |
| Отсутствует настроенный ключ | 503 `ML_PROVIDER_NOT_CONFIGURED` | Сетевого вызова нет |
| HTTP 401/403 или машинный auth code | 503 `ML_PROVIDER_AUTH_ERROR` | Исправить подключение проекта |
| HTTP 402 или `insufficient_quota`, включая 429 | 503 `ML_PROVIDER_QUOTA_EXCEEDED` | Проверить биллинг и лимит проекта |
| HTTP 429 без quota или `rate_limit_exceeded` | 503 `ML_RATE_LIMITED` | `retryable=true`. Валидный `Retry-After` передаётся в секундах |
| Ошибка модели, параметра или схемы у провайдера | 503 `ML_PROVIDER_CONFIG_ERROR` | Исправить серверную конфигурацию |
| HTTP 408/504 или исчерпан дедлайн | 504 `ML_TIMEOUT` | Повторы определяет Core |
| Временная сеть, 5xx кроме 504, `server_error`/`overloaded` | 503 `ML_UNAVAILABLE` | Повторы определяет Core |
| `refusal` или `content_filter` | 422 `ML_POLICY_REFUSAL` | Завершение без repair |
| Исчерпаны две семантические попытки | 502 с соответствующим MI-007 кодом | Проверить частоту ошибки и остаток бюджета |
| Неожиданный envelope | 502 `ML_INVALID_RESPONSE` | Во внешний ответ попадает фиксированное описание |

Сервис классифицирует статусы и машинные атрибуты. Строки ошибок провайдера и
полный диалог не входят в HTTP-ошибку ML. Для диагностики используются
`X-Correlation-ID`, длительность и число физических вызовов. [Каталог MI-007](api.md#ошибки-и-retry-after)

### Метаданные токенов

| OpenAI Responses | Публичный `meta` |
| --- | --- |
| `usage.input_tokens` | `prompt_tokens` |
| `usage.output_tokens` | `completion_tokens` |
| `usage.output_tokens_details.reasoning_tokens` | `reasoning_tokens` |

`provider_attempts` считает фактически начатые запросы. Каждый счётчик
агрегируется только при достоверных данных всех физических попыток, включая
repair. Если данных о счётчике нет, значение `null`. При детерминированном
завершении Interviewer без inference `prompt_tokens` и `completion_tokens`
равны нулю, `reasoning_tokens` равно `null`. Reasoning уже входит в выходные
токены и отдельно не прибавляется в итоговом бюджете.

## Отличия обработки QGen

Генератор использует ту же упаковку Responses API, собственный ключ или
резервный `OPENAI_API_KEY` и тот же `OPENAI_BASE_URL`. Отказы после старта
задания отражаются в `status` и `warnings` итогового HTTP 200. Ранние ошибки
входа, конфликта журнала, вместимости и конфигурации имеют отдельный
`QGEN_*` envelope. `insufficient_quota` при 429 прекращает повторы этапа,
временный 429 допускает ограниченный retry. Отказ `content_filter` завершает
задание с предупреждением `policy_refusal` и сохраняет ранее принятые
черновики.

Оценка стоимости наследует настройки демо. Для Sol план и ревью используют
ставки 2 и 10 USD за миллион входных и выходных токенов. Для Luna черновики
и правки используют 0.1 и 0.5. При коротком контексте входная часть
умножается на 1.25, выходная на 1. При `input_tokens > 272000` коэффициенты
2.5 и 1.5. Для резерва до вызова вход оценивается по размеру payload
в UTF-8 плюс 1024, выход — по лимиту этапа. После вызова расчёт использует
`usage.input_tokens` и `usage.output_tokens`, если они известны. При потере
ответа, отсутствии usage или остановке после отправки часть резерва сохраняется
в `reserved_uncertain_usd`. Эти расчёты обслуживают локальную политику и
сверяются с фактическим биллингом OpenAI отдельно. [QGen и устойчивость](question-generation.md) · [Текущие тарифы OpenAI](https://developers.openai.com/api/docs/pricing)

## Отличия от ветки C# OpenRouter

| Область | Ветка C# OpenAI | Ветка C# OpenRouter |
| --- | --- | --- |
| Настройки доступа | `OPENAI_API_KEY` и `OPENAI_BASE_URL` | `OPENROUTER_API_KEY` и `OPENROUTER_BASE_URL` |
| Текстовый API | `/responses`, `input`, `text.format` | `/chat/completions`, `messages`, `response_format` |
| Выход модели | `output[].content[].text` | `choices[0].message.content` |
| Профиль QGen | Sol + Luna, оценка стоимости из usage и ставок | Свои writer/fallback/reviewer, стоимость из ответа OpenRouter |
| Файлы QGen | Совместимы с Python-демо OpenAI при той же policy | Своя policy и отпечатки отдельных вызовов |

HTTP-маршруты Core, snake_case DTO, локальная обработка аудио и Groq остаются
совместимыми с первой веткой. Для переключения провайдера разведите постоянные
тома и завершите активные задания прежним исполнителем. [Переключение и откат](deployment.md#переключение-с-openrouter-и-откат)
