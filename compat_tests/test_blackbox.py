import json
import socket
import subprocess
import time
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from datetime import UTC, datetime, timedelta
from email import policy
from email.parser import BytesParser
from threading import Event
from uuid import uuid4

import httpx
import pytest
from conftest import ROOT, Reply
from jsonschema import Draft202012Validator

INTERVIEW_PATH = "/api/v1/interviewer"
EVALUATOR_PATH = "/api/v1/evaluator"
ASR_PATH = "/api/v1/transcriptions"
QGEN_PATH = "/api/v1/question-generation"
BANK_PATH = "/api/v1/question-bank/generate"

INTERVIEWER = {
    "question": "Что делает GROUP BY?",
    "criteria": [{"criterion_id": "grouping", "description": "Семантика группировки"}],
    "dialogue": [{"role": "candidate", "content": "Группирует строки."}],
    "follow_up_count": 0,
    "max_follow_ups": 3,
}

EVALUATOR = {
    "question": INTERVIEWER["question"],
    "reference_answer": "Группирует строки для вычисления агрегатов.",
    "target_level": "Middle",
    "criteria": [
        {
            **INTERVIEWER["criteria"][0],
            "anchors": [
                {"score": 0, "description": "Нет ответа"},
                {"score": 1, "description": "Верно"},
            ],
        }
    ],
    "dialogue": [{"role": "Candidate", "content": "Группирует строки."}],
}

FOLLOW_UP = {"action": "follow_up", "message": "Что произойдёт при наличии NULL?"}
EVALUATION = {
    "criteria": [
        {
            "criterion_id": "grouping",
            "score": 1,
            "status": "correct",
            "comment": "Объяснена группировка.",
            "evidence": ["Группирует строки."],
        }
    ],
    "summary": "Дан корректный ответ.",
    "recommendations": [],
}

EXAMPLE = json.loads((ROOT / "examples/question_generation/result.json").read_text())["questions"][
    0
]
CANDIDATE = {key: EXAMPLE[key] for key in ("text", "skills", "criteria", "grade_configs")}
REVIEW = EXAMPLE["generation"]["review"]
PLAN = {
    "targets": [
        {
            "intent": "Объяснить, как SQL агрегаты обрабатывают NULL.",
            "boundaries": "Одна таблица без соединений.",
        }
    ]
}
BANK = {
    "specialization": "analytics",
    "topic": "SQL",
    "min_grade": "middle",
    "difficulty": "medium",
    "count": 2,
}


def completion(value, finish="stop", usage=None):
    text = json.dumps(value, ensure_ascii=False) if isinstance(value, dict) else value
    status = "incomplete" if finish == "length" else "completed"
    return Reply(
        {
            "status": status,
            "error": None,
            "incomplete_details": {"reason": "max_output_tokens"} if finish == "length" else None,
            "output": [
                {"type": "reasoning", "summary": []},
                {
                    "type": "message",
                    "role": "assistant",
                    "status": "completed",
                    "phase": "commentary",
                    "content": [{"type": "output_text", "text": "Commentary is ignored."}],
                },
                {
                    "type": "message",
                    "role": "assistant",
                    "status": "completed",
                    "phase": "final_answer",
                    "content": [{"type": "output_text", "text": text}] if text is not None else [],
                },
            ],
            "usage": usage
            if usage is not None
            else {
                "input_tokens": 23,
                "output_tokens": 7,
                "output_tokens_details": {"reasoning_tokens": 0},
            },
        }
    )


def request_id():
    return {
        "request_id": str(uuid4()),
        "area": "sql",
        "grade": "Middle",
        "count": 1,
        "bank_context_complete": True,
    }


def schema(operation, direction):
    return Draft202012Validator(
        json.loads((ROOT / f"{operation}_{direction}.schema.json").read_text())
    )


def comparable(response):
    body = (
        response.json()
        if response.headers.get("content-type") == "application/json"
        else response.content
    )
    if isinstance(body, dict):
        if "meta" in body:
            assert isinstance(body["meta"].get("duration_ms"), int)
            body["meta"].pop("duration_ms")
        if "metrics" in body:
            assert body["metrics"]["elapsed_seconds"] >= 0
            body["metrics"].pop("elapsed_seconds")
        if "ml_received_at" in body:
            assert datetime.fromisoformat(body.pop("ml_received_at")).tzinfo is not None
            assert body.pop("queue_ms") >= 0
            assert body.pop("processing_ms") >= 0
        details = body.get("error", {}).get("details", {})
        if "correlation_id" in details:
            assert details["correlation_id"] == response.headers["X-Correlation-ID"]
            del details["correlation_id"]
    correlation = response.headers.get("X-Correlation-ID")
    if correlation:
        assert len(correlation) == 32
        int(correlation, 16)
    return (
        response.status_code,
        response.headers.get("content-type"),
        response.headers.get("retry-after"),
        bool(correlation),
        body,
    )


def parse_calls(service):
    return [
        (path, authorization, json.loads(body)) for path, _, authorization, body in service.calls
    ]


def differential(host, provider, method, path, *, replies=(), env=None, **request):
    reference, port = provider(replies), provider(replies)
    with (
        host("python", reference, **(env or {})) as python,
        host("csharp", port, **(env or {})) as csharp,
    ):
        left, right = (service.request(method, path, **request) for service in (python, csharp))
        assert comparable(left) == comparable(right), csharp.logs.read_text()
    return right, reference, port


def test_surface_and_readiness(host, provider):
    upstream = provider()
    with host("python", upstream) as python, host("csharp", upstream) as csharp:
        for path in (
            "/health",
            "/health/live",
            "/health/ready",
            "/openapi.json",
            "/docs",
            "/redoc",
            "/docs/oauth2-redirect",
            "/missing",
            "/HEALTH",
        ):
            assert comparable(python.request("GET", path)) == comparable(
                csharp.request("GET", path)
            )
        for path in ("/health", INTERVIEW_PATH, EVALUATOR_PATH, BANK_PATH, QGEN_PATH, ASR_PATH):
            assert comparable(python.request("PUT", path)) == comparable(
                csharp.request("PUT", path)
            )
        for path in ("/health", INTERVIEW_PATH, EVALUATOR_PATH, BANK_PATH, QGEN_PATH, ASR_PATH):
            for service in (python, csharp):
                response = service.request("POST", path + "/?probe=1")
                assert response.status_code == 307
                assert response.headers["location"] == service.url + path + "?probe=1"
    assert not upstream.calls


def test_readiness_without_key_and_hard_limit(host, provider):
    upstream = provider()
    with (
        host("python", upstream, OPENAI_API_KEY="") as python,
        host("csharp", upstream, OPENAI_API_KEY="") as csharp,
    ):
        assert comparable(python.request("GET", "/health/ready")) == comparable(
            csharp.request("GET", "/health/ready")
        )
        for payload in (INTERVIEWER, INTERVIEWER | {"max_follow_ups": 0}):
            ours = csharp.post(INTERVIEW_PATH, json=payload)
            assert comparable(python.post(INTERVIEW_PATH, json=payload)) == comparable(ours)
            schema("interviewer", "output").validate(ours.json())
    assert not upstream.calls


@pytest.mark.parametrize(
    "body",
    [
        {},
        [],
        "text",
        INTERVIEWER | {"max_follow_ups": "2"},
        INTERVIEWER | {"max_follow_ups": True},
        INTERVIEWER | {"max_follow_ups": -1},
        INTERVIEWER | {"deadline_at": None},
        INTERVIEWER | {"deadline_at": "2026-01-03T00:00:00+01:00"},
        INTERVIEWER | {"deadline_at": "2026-02-31T00:00:00+00:00"},
        INTERVIEWER | {"question": "\t\u3000"},
        INTERVIEWER | {"other": True},
        INTERVIEWER | {"dialogue": [{"role": "CANDIDATE", "content": "ответ"}]},
        INTERVIEWER | {"criteria": [*INTERVIEWER["criteria"], *INTERVIEWER["criteria"]]},
    ],
)
def test_interviewer_validation(host, provider, body):
    response, reference, candidate = differential(host, provider, "POST", INTERVIEW_PATH, json=body)
    assert response.status_code == 422
    assert not reference.calls and not candidate.calls
    schema("interviewer", "output").validate(response.json())


def test_malformed_bodies(host, provider):
    upstream = provider()
    with host("python", upstream) as python, host("csharp", upstream) as csharp:
        for path in INTERVIEW_PATH, EVALUATOR_PATH, QGEN_PATH, BANK_PATH:
            for body in b"{", b'{"a":', b"[]", b"null", b"false", b"":
                headers = {"Content-Type": "application/json"}
                left = python.post(path, content=body, headers=headers)
                right = csharp.post(path, content=body, headers=headers)
                assert comparable(left) == comparable(right), (path, body, left.text, right.text)


@pytest.mark.parametrize(
    "path, payload, outcome",
    [
        (INTERVIEW_PATH, INTERVIEWER, FOLLOW_UP),
        (EVALUATOR_PATH, EVALUATOR, EVALUATION),
        (
            INTERVIEW_PATH,
            INTERVIEWER | {"dialogue": [{"role": "Candidate", "content": "Ответ 🧪 & SQL"}]},
            FOLLOW_UP,
        ),
    ],
)
@pytest.mark.parametrize("effort", ["low", "medium"])
def test_llm_success_and_exact_provider_payload(host, provider, path, payload, outcome, effort):
    response, reference, candidate = differential(
        host,
        provider,
        "POST",
        path,
        json=payload,
        replies=[completion(outcome)],
        env={"OPENAI_REASONING_EFFORT": effort},
    )
    assert response.status_code == 200
    assert parse_calls(reference) == parse_calls(candidate)
    endpoint, authorization, body = parse_calls(candidate)[0]
    assert endpoint == "/api/v1/responses"
    assert authorization == "Bearer fixture-interview"
    assert body["model"] == "gpt-6.2-sol"
    assert body["store"] is False
    assert body["input"][0]["role"] == "developer"
    assert body["text"]["format"]["strict"] is True
    assert body["max_output_tokens"] == (4096 if path == INTERVIEW_PATH else 12288)
    schema(path.split("/")[-1], "output").validate(response.json())


@pytest.mark.parametrize(
    "invalid",
    [
        completion(None),
        completion(""),
        completion('{"action":', finish="length"),
        completion('{"action":'),
        completion("null"),
        completion("[]"),
        completion("{}"),
        completion({"action": "complete", "message": "bad"}),
    ],
)
def test_semantic_repair(host, provider, invalid):
    response, reference, candidate = differential(
        host,
        provider,
        "POST",
        INTERVIEW_PATH,
        json=INTERVIEWER,
        replies=[invalid, completion(FOLLOW_UP)],
    )
    assert response.status_code == 200
    assert response.json()["meta"]["provider_attempts"] == 2
    assert parse_calls(reference) == parse_calls(candidate)


@pytest.mark.parametrize(
    "reply,code,expected",
    [
        (Reply({"error": {"message": "redacted"}}, 401), "ML_PROVIDER_AUTH_ERROR", 503),
        (
            Reply({"error": {"code": "insufficient_credits"}}, 200),
            "ML_PROVIDER_QUOTA_EXCEEDED",
            503,
        ),
        (Reply({"error": {"param": "text.format"}}, 400), "ML_PROVIDER_CONFIG_ERROR", 503),
        (Reply({}, 429, {"Retry-After": "9"}), "ML_RATE_LIMITED", 503),
        (Reply({}, 503), "ML_UNAVAILABLE", 503),
        (Reply({}, 504), "ML_TIMEOUT", 504),
        (
            Reply({"error": {"code": "rate_limit_exceeded"}}, headers={"Retry-After": "2"}),
            "ML_RATE_LIMITED",
            503,
        ),
        (
            Reply({"status": "incomplete", "incomplete_details": {"reason": "content_filter"}}),
            "ML_POLICY_REFUSAL",
            422,
        ),
        (
            Reply(
                {
                    "status": "completed",
                    "output": [
                        {
                            "type": "message",
                            "role": "assistant",
                            "content": [{"type": "refusal", "refusal": "test"}],
                        }
                    ],
                }
            ),
            "ML_POLICY_REFUSAL",
            422,
        ),
        (Reply({"status": "completed", "output": [{}]}), "ML_INVALID_RESPONSE", 502),
        (Reply({"status": "queued", "output": []}), "ML_INVALID_RESPONSE", 502),
    ],
)
def test_provider_failure_matrix(host, provider, reply, code, expected):
    response, upstream, candidate = differential(
        host, provider, "POST", INTERVIEW_PATH, json=INTERVIEWER, replies=[reply]
    )
    assert (response.status_code, response.json()["error"]["code"]) == (expected, code)
    assert len(upstream.calls) == len(candidate.calls) == 1


def test_deadline_reserve(host, provider):
    old = (datetime.now(UTC) + timedelta(seconds=2)).isoformat()
    result, python, candidate = differential(
        host, provider, "POST", INTERVIEW_PATH, json=INTERVIEWER | {"deadline_at": old}
    )
    assert result.status_code == 504
    assert not python.calls and not candidate.calls


def test_one_budget_and_timeout(host, provider):
    release = Event()
    replies = [Reply(completion(FOLLOW_UP).body, hold=release)]
    try:
        result, python, candidate = differential(
            host,
            provider,
            "POST",
            INTERVIEW_PATH,
            json=INTERVIEWER,
            replies=replies,
            env={"LLM_REQUEST_TIMEOUT_SECONDS": "0.5"},
        )
        assert result.status_code == 504
        assert 350 <= result.json()["meta"]["duration_ms"] < 3000
        assert len(python.calls) == len(candidate.calls) == 1
    finally:
        release.set()


@pytest.mark.parametrize(
    "change",
    [
        {"criterion_id": "wrong"},
        {"score": 7},
        {"evidence": ["Выдуманная цитата"]},
        {"status": "partial"},
        {"status": "absent", "score": 1, "evidence": []},
        {"evidence": ["Группирует строки.", "Группирует строки."]},
    ],
)
def test_evaluator_domain_repair_rejected_with_schema_error(host, provider, change):
    result = deepcopy(EVALUATION)
    result["criteria"][0].update(change)
    response, upstream, candidate = differential(
        host,
        provider,
        "POST",
        EVALUATOR_PATH,
        json=EVALUATOR,
        replies=[completion(result), completion(result)],
    )
    assert response.status_code == 502
    assert parse_calls(upstream) == parse_calls(candidate)


def test_legacy_question_bank_success_and_errors(host, provider):
    upstream = provider()
    with host("python", upstream) as python, host("csharp", upstream) as csharp:
        for payload in (
            BANK,
            {},
            BANK | {"count": 0},
            BANK | {"topic": " "},
            BANK | {"min_grade": "Middle"},
            BANK | {"extra": 1},
        ):
            assert comparable(python.post(BANK_PATH, json=payload)) == comparable(
                csharp.post(BANK_PATH, json=payload)
            )
    assert not upstream.calls


def test_question_generation_full_result_provider_payload_and_restart(host, provider, tmp_path):
    payload = request_id()
    baseline, candidate = (
        provider([completion(PLAN), completion(CANDIDATE), completion(REVIEW)]),
        provider([]),
    )
    # ASR_PATH Python terminal checkpoint must replay verbatim after replacing the service with C#.
    shared = tmp_path / "shared"
    with host("python", baseline, state=shared) as python:
        left = python.post(QGEN_PATH, json=payload)
        assert left.status_code == 200 and left.json()["status"] == "completed", left.text
    with host("csharp", candidate, state=shared) as csharp:
        replay = csharp.post(QGEN_PATH, json=payload)
        assert replay.json() == left.json(), csharp.logs.read_text()
        conflict = csharp.post(QGEN_PATH, json=payload | {"comment": "другое"})
        assert conflict.status_code == 409
        assert conflict.json()["error"]["code"] == "QGEN_IDEMPOTENCY_CONFLICT"
    assert not candidate.calls

    upstream = provider([completion(PLAN), completion(CANDIDATE), completion(REVIEW)])
    new_state = tmp_path / "native"
    with host("csharp", upstream, state=new_state) as csharp:
        right = csharp.post(QGEN_PATH, json=payload)
        assert comparable(left) == comparable(right), csharp.logs.read_text()
        schema("question_generation", "output").validate(right.json())
    assert parse_calls(baseline) == parse_calls(upstream)
    with host("python", candidate, state=new_state) as python:
        assert python.post(QGEN_PATH, json=payload).json() == right.json()
    assert not candidate.calls


def test_question_generation_dedup_and_repair(host, provider):
    defect = deepcopy(REVIEW)
    defect["checks"]["distinctness"] = False
    defect["defects"] = [
        {
            "severity": "major",
            "path": "text",
            "explanation": "Эта операция уже проверяется.",
            "required_change": "Выбрать другой аспект SQL.",
        }
    ]
    newer = deepcopy(CANDIDATE)
    newer["text"] = "Как объяснить результат подсчёта строк после применения WHERE?"
    payload = request_id() | {
        "existing_questions": [{"id": "test", "text": "Что делает SUM?", "area": "sql"}]
    }
    replies = [
        completion(PLAN),
        completion(CANDIDATE),
        completion(REVIEW),
        completion(defect),
        completion(newer),
        completion(REVIEW),
        completion(REVIEW),
    ]
    reply, python, candidate = differential(
        host, provider, "POST", QGEN_PATH, replies=replies, json=payload
    )
    assert reply.json()["status"] == "completed"
    assert reply.json()["questions"][0]["text"] == newer["text"]
    assert parse_calls(python) == parse_calls(candidate)


def test_question_generation_validation_and_budget(host, provider):
    env = {"QUESTIONGEN_POLICY__MAX_COST_USD": "0.00001"}
    upstream = provider()
    with host("python", upstream, **env) as python, host("csharp", upstream, **env) as csharp:
        base = request_id()
        for request in (
            {},
            base | {"request_id": None},
            base | {"request_id": "../checkpoint"},
            base | {"area": "  "},
            base | {"count": "1"},
            base | {"grade": "middle"},
            base | {"specialization": "backend"},
            base | {"bank_context_complete": "true"},
            base | {"materials": [{"id": "matrix:other", "text": "text"}]},
            base | {"materials": [{"id": "one", "text": "x"}] * 2},
            base | {"materials": [{"id": str(i), "text": "я" * 5500} for i in range(12)]},
            base,
        ):
            left = python.post(QGEN_PATH, json=request)
            right = csharp.post(QGEN_PATH, json=request)
            assert comparable(left) == comparable(right), csharp.logs.read_text()
        for content, headers in (
            (b"{}", {"Content-Type": "text/plain"}),
            (b"x" * 262145, {"Content-Type": "application/json"}),
        ):
            assert comparable(
                python.post(QGEN_PATH, content=content, headers=headers)
            ) == comparable(csharp.post(QGEN_PATH, content=content, headers=headers))
    assert not upstream.calls


def test_generation_capacity_and_recovery_from_process_kill(host, provider, tmp_path):
    release = Event()
    held_review = completion(REVIEW)
    held_review.hold = release
    first = provider([completion(PLAN), completion(CANDIDATE), held_review])
    second = provider([completion(REVIEW)])
    payload = request_id()
    shared = tmp_path / "crash-recovery"
    try:
        with host("csharp", first, state=shared) as service, ThreadPoolExecutor() as pool:
            pending = pool.submit(service.post, QGEN_PATH, json=payload)
            first.wait_calls(3)
            busy = service.post(QGEN_PATH, json=payload)
            assert busy.status_code == 409 and busy.json()["error"]["code"] == "QGEN_JOB_BUSY"
            capacity = service.post(QGEN_PATH, json=request_id())
            assert capacity.status_code == 503 and capacity.headers["Retry-After"] == "2"
            service.stop(kill=True)
            with pytest.raises(httpx.HTTPError):
                pending.result(timeout=5)
        with host("csharp", second, state=shared) as service:
            response = service.post(QGEN_PATH, json=payload)
            assert response.status_code == 200, service.logs.read_text()
            body = response.json()
            assert body["status"] == "completed"
            assert body["metrics"]["calls"] == 4
            assert body["metrics"]["reserved_uncertain_usd"] > 0
            assert len(second.calls) == 1
    finally:
        release.set()


def webm(tmp_path, name, source, duration=None):
    file = tmp_path / name
    timeout = ["-t", str(duration)] if duration else []
    subprocess.run(
        [
            "ffmpeg",
            "-v",
            "error",
            "-f",
            "lavfi",
            "-i",
            source,
            *timeout,
            "-ac",
            "1",
            "-c:a",
            "libopus",
            str(file),
        ],
        check=True,
    )
    return file.read_bytes()


def deadline(seconds=30):
    return (datetime.now(UTC) + timedelta(seconds=seconds)).isoformat()


def multipart(audio, mime="audio/webm", *, until=None):
    return {
        "files": {"file": ("sample.webm", audio, mime)},
        "data": {
            "attempt_id": "12345678-4321-4321-4321-123456789abc",
            "specialization_id": "87654321-4321-4321-4321-123456789abc",
            "question_text": "Вопрос о GROUP BY " + "🧪" * 240,
            "deadline_at": until or deadline(),
        },
    }


def fields(call):
    path, content_type, authorization, raw = call
    form = BytesParser(policy=policy.default).parsebytes(
        b"Content-Type: " + content_type.encode() + b"\r\n\r\n" + raw
    )
    return (
        path,
        authorization,
        {
            part.get_param("name", header="content-disposition"): part.get_payload(decode=True)
            for part in form.iter_parts()
        },
    )


@pytest.mark.parametrize(
    "reply, status",
    [
        (Reply({"text": " Это транскрипция. ", "segments": []}), 200),
        (Reply({}, 429, {"Retry-After": "12"}), 503),
        (Reply({}, 401), 503),
        (Reply({"text": "Шум", "segments": [{"no_speech_prob": 0.8, "avg_logprob": -2}]}), 422),
    ],
)
def test_asr_decode_vad_and_groq_contract(host, provider, tmp_path, reply, status):
    voice = webm(
        tmp_path,
        "voice.webm",
        "flite=text='Technical interview question about SQL and data streams':voice=slt",
    )
    result, baseline, port = differential(
        host, provider, "POST", ASR_PATH, replies=[reply], **multipart(voice)
    )
    assert result.status_code == status
    assert len(baseline.calls) == len(port.calls) == 1
    assert fields(baseline.calls[0]) == fields(port.calls[0])


def test_asr_bad_audio_limits_and_deadline(host, provider, tmp_path):
    silence = webm(tmp_path, "silent.webm", "anullsrc=r=16000:cl=mono", 2)
    long = webm(tmp_path, "long.webm", "anullsrc=r=16000:cl=mono", 181)
    upstream = provider()
    with host("python", upstream) as python, host("csharp", upstream) as csharp:
        for kwargs in (
            multipart(b""),
            multipart(b"x", "audio/wav"),
            multipart(b"invalid"),
            multipart(silence),
            multipart(long),
            multipart(silence, until=deadline(-1)),
            multipart(silence, until="2099-12-03T00:00:00"),
            multipart(b"x" * 25_000_001),
            {"data": {}},
            {"content": b"", "headers": {"content-type": "multipart/form-data"}},
        ):
            left = python.post(ASR_PATH, **kwargs)
            right = csharp.post(ASR_PATH, **kwargs)
            assert comparable(left) == comparable(right), (
                left.text,
                right.text,
                csharp.logs.read_text(),
            )
    assert not upstream.calls


def test_disconnect_releases_asr_slot(host, provider, tmp_path):
    voice = webm(
        tmp_path, "speech.webm", "flite=text='Please describe how a database index works':voice=slt"
    )
    release = Event()
    held = Reply({"text": "ответ"}, hold=release)
    upstream = provider([held] * 4 + [Reply({"text": "новый ответ"})])
    try:
        with host("csharp", upstream) as csharp:
            sockets = []
            try:
                for _ in range(4):
                    prepared = httpx.Request("POST", csharp.url + ASR_PATH, **multipart(voice))
                    data = prepared.read()
                    headers = b"".join(
                        key + b": " + value + b"\r\n" for key, value in prepared.headers.raw
                    )
                    connection = socket.create_connection(("127.0.0.1", csharp.port), timeout=5)
                    connection.sendall(
                        b"POST " + ASR_PATH.encode() + b" HTTP/1.1\r\n" + headers + b"\r\n" + data
                    )
                    sockets.append(connection)
                upstream.wait_calls(4)
            finally:
                for connection in sockets:
                    connection.close()
            start = time.monotonic()
            response = csharp.post(ASR_PATH, **multipart(voice))
            assert (
                response.status_code == 200 and response.json()["recognized_text"] == "новый ответ"
            )
            assert time.monotonic() - start < 8
    finally:
        release.set()


@pytest.mark.parametrize("first_kind,second_kind", [("python", "csharp"), ("csharp", "python")])
def test_interrupted_checkpoint_crosses_runtime_boundary(
    host,
    provider,
    tmp_path,
    first_kind,
    second_kind,
):
    release = Event()
    pending_review = completion(REVIEW)
    pending_review.hold = release
    first = provider([completion(PLAN), completion(CANDIDATE), pending_review])
    second = provider([completion(REVIEW)])
    payload = request_id() | {"comment": "Объяснить NULL ✨ и \u2028 перенос."}
    state = tmp_path / "move-checkpoint"
    try:
        with host(first_kind, first, state=state) as original, ThreadPoolExecutor() as pool:
            request = pool.submit(original.post, QGEN_PATH, json=payload)
            first.wait_calls(3)
            # Locks are the same Linux flock files while the old process is alive.
            with host(second_kind, second, state=state) as next_host:
                assert (
                    next_host.post(QGEN_PATH, json=payload).json()["error"]["code"]
                    == "QGEN_JOB_BUSY"
                )
                assert (
                    next_host.post(QGEN_PATH, json=request_id()).json()["error"]["code"]
                    == "QGEN_CAPACITY_EXCEEDED"
                )
                original.stop(kill=True)
                with pytest.raises(httpx.HTTPError):
                    request.result(timeout=5)
                response = next_host.post(QGEN_PATH, json=payload)
                assert response.status_code == 200 and response.json()["status"] == "completed", (
                    response.text
                )
                assert response.json()["metrics"]["calls"] == 4
                assert response.json()["metrics"]["reserved_uncertain_usd"] > 0
                assert len(second.calls) == 1
    finally:
        release.set()


def test_concurrent_interview_requests_keep_independent_usage(host, provider):
    upstream = provider(
        [
            completion(FOLLOW_UP, usage={"input_tokens": 23, "output_tokens": 7}),
        ]
        * 12
    )
    with host("csharp", upstream) as service, ThreadPoolExecutor(max_workers=8) as pool:
        futures = [pool.submit(service.post, INTERVIEW_PATH, json=INTERVIEWER) for _ in range(12)]
        responses = [future.result(timeout=10) for future in futures]
        assert service.request("GET", "/health/ready").status_code == 200

    assert len({response.headers["X-Correlation-ID"] for response in responses}) == 12
    for response in responses:
        assert response.status_code == 200, (response.text, len(upstream.calls))
        assert response.json()["meta"] | {"duration_ms": 0} == {
            "duration_ms": 0,
            "provider_attempts": 1,
            "prompt_tokens": 23,
            "completion_tokens": 7,
            "reasoning_tokens": None,
        }


def test_invalid_generation_settings_do_not_break_runtime(host, provider):
    upstream = provider()
    with (
        host("python", upstream, QUESTIONGEN_MAX_CONCURRENT="0") as python,
        host("csharp", upstream, QUESTIONGEN_MAX_CONCURRENT="0") as csharp,
    ):
        for service in (python, csharp):
            assert service.request("GET", "/health/ready").status_code == 200
            assert (
                service.post(INTERVIEW_PATH, json=INTERVIEWER | {"max_follow_ups": 0}).status_code
                == 200
            )
        payload = request_id()
        assert comparable(python.post(QGEN_PATH, json=payload)) == comparable(
            csharp.post(QGEN_PATH, json=payload)
        )


def test_generation_partial_retains_draft_and_unverified_candidate(host, provider):
    plan = deepcopy(PLAN)
    plan["targets"].append(
        {
            "intent": "Объяснить, как условие WHERE отфильтровывает строки.",
            "boundaries": "Один запрос с простым предикатом.",
        }
    )
    candidate = deepcopy(CANDIDATE)
    candidate["text"] = "Как объяснить результат подсчёта строк после применения WHERE?"
    calls = [
        completion(plan),
        completion(CANDIDATE),
        completion(REVIEW),
        completion(candidate),
        Reply({"error": {"code": 403}}, 403),
    ]
    reply, baseline, port = differential(
        host,
        provider,
        "POST",
        QGEN_PATH,
        replies=calls,
        json=request_id() | {"count": 2},
    )
    result = reply.json()
    schema("question_generation", "output").validate(result)
    assert result["status"] == "partial"
    assert len(result["questions"]) == len(result["rejected_candidates"]) == 1
    assert result["rejected_candidates"][0]["quality_status"] == "unverified"
    assert result["metrics"]["calls"] == 5
    assert parse_calls(baseline) == parse_calls(port)


@pytest.mark.parametrize("quota", [True, False])
def test_question_generation_distinguishes_quota_from_rate_limit(host, provider, quota):
    error = {"code": "insufficient_quota" if quota else "rate_limit_exceeded"}
    calls = [Reply({"error": error}, 429)]
    if not quota:
        calls.extend([completion(PLAN), completion(CANDIDATE), completion(REVIEW)])
    response, baseline, candidate = differential(
        host, provider, "POST", QGEN_PATH, replies=calls, json=request_id()
    )
    result = response.json()
    schema("question_generation", "output").validate(result)
    assert result["metrics"]["calls"] == len(calls)
    assert result["metrics"]["reserved_uncertain_usd"] == 0
    assert parse_calls(baseline) == parse_calls(candidate)
    if quota:
        assert result["status"] == "failed"
        assert result["metrics"]["cost_usd"] == 0
        assert "http_429" in {item["code"] for item in result["warnings"]}
    else:
        assert result["status"] == "completed"
        assert result["metrics"]["cost_usd"] == pytest.approx(0.000261375)


def test_question_generation_content_filter_stops_without_another_attempt(host, provider):
    refusal = Reply({"status": "incomplete", "incomplete_details": {"reason": "content_filter"}})
    response, baseline, candidate = differential(
        host, provider, "POST", QGEN_PATH, replies=[refusal], json=request_id()
    )
    result = response.json()
    assert result["status"] == "failed"
    assert result["metrics"]["calls"] == 1
    assert result["metrics"]["reserved_uncertain_usd"] > 0
    assert {"policy_refusal", "cost_uncertain"} <= {item["code"] for item in result["warnings"]}
    assert parse_calls(baseline) == parse_calls(candidate)
