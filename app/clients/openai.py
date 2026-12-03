import math
from datetime import UTC, datetime
from email.utils import parsedate_to_datetime
from typing import Any

import httpx
from pydantic import BaseModel

from app.errors import MLErrorCode, MLServiceError, ProviderNotConfigured
from app.generation import GenerationContext
from app.settings import Settings

_SCHEMA_OMITTED_KEYWORDS = {
    "title",
    "description",
    "default",
    "oneOf",
    "allOf",
    "uniqueItems",
    "pattern",
}


def _provider_schema(schema: dict[str, Any]) -> dict[str, Any]:
    """Use the strict API subset while keeping the application validators intact."""
    result = {key: value for key, value in schema.items() if key not in _SCHEMA_OMITTED_KEYWORDS}
    for key in ("properties", "$defs"):
        if key in result:
            result[key] = {name: _provider_schema(child) for name, child in result[key].items()}
    if "properties" in result:
        result["required"] = list(result["properties"])
        result["additionalProperties"] = False
    if "items" in result:
        result["items"] = _provider_schema(result["items"])
    if "anyOf" in result:
        result["anyOf"] = [_provider_schema(child) for child in result["anyOf"]]
    return result


def responses_payload(
    model: str,
    messages: list[dict[str, str]],
    response_model: type[BaseModel],
    max_output_tokens: int,
    reasoning_effort: str = "low",
) -> dict[str, Any]:
    return {
        "model": model,
        "input": [
            {**item, "role": "developer" if item["role"] == "system" else item["role"]}
            for item in messages
        ],
        "store": False,
        "service_tier": "default",
        "reasoning": {"effort": reasoning_effort},
        "max_output_tokens": max_output_tokens,
        "text": {
            "format": {
                "type": "json_schema",
                "name": response_model.__name__,
                "strict": True,
                "schema": _provider_schema(response_model.model_json_schema()),
            },
        },
    }


def retry_after_seconds(value: str | None) -> int | None:
    if value is None:
        return None
    value = value.strip()
    if value.isascii() and value.isdecimal():
        # Untrusted header sizes are bounded by the HTTP transport.
        try:
            return int(value)
        except ValueError:
            return None
    try:
        date = parsedate_to_datetime(value)
        if date.tzinfo is None:
            return None
        return max(0, math.ceil((date - datetime.now(UTC)).total_seconds()))
    except (TypeError, ValueError, OverflowError):
        return None


AUTH_CODES = {
    "invalid_api_key",
    "authentication_error",
    "permission_denied",
    "access_denied",
    "region_not_supported",
    "country_not_supported",
    "provider_access_denied",
}
QUOTA_CODES = {
    "insufficient_quota",
    "quota_exceeded",
    "insufficient_credits",
    "insufficient_balance",
    "billing_hard_limit_reached",
    "payment_required",
}
CONFIG_CODES = {
    "model_not_found",
    "invalid_model",
    "invalid_json_schema",
    "unsupported_value",
    "invalid_provider",
    "invalid_request_error",
    "unsupported_parameter",
    "unsupported_model",
    "no_endpoints_found",
}
CONFIG_PARAMS = {
    "model",
    "provider",
    "text",
    "text.format",
    "max_output_tokens",
    "temperature",
    "reasoning",
    "route",
    "endpoint",
}


def upstream_status(error: object) -> int | None:
    if not isinstance(error, dict):
        return None
    value = error.get("code")
    if isinstance(value, str) and value.isascii() and len(value) == 3 and value.isdecimal():
        value = int(value)
    return value if type(value) is int and 400 <= value <= 599 else None


def upstream_error(status: int, error: object, retry_after: str | None) -> MLServiceError:
    # Only documented machine codes/parameter names are classified. Never search
    # arbitrary provider message text (which can contain echoed user input).
    signals = set()
    statuses = {status}
    parameter = None
    if isinstance(error, dict):
        for field in ("code", "type"):
            value = error.get(field)
            if isinstance(value, str):
                signals.add(value.lower())
        code = upstream_status(error)
        if code is not None:
            statuses.add(code)
        parameter = error.get("param")
    if signals & AUTH_CODES or statuses & {401, 403}:
        code = MLErrorCode.PROVIDER_AUTH_ERROR
    elif signals & QUOTA_CODES or 402 in statuses:
        code = MLErrorCode.PROVIDER_QUOTA_EXCEEDED
    elif signals & CONFIG_CODES or (
        statuses & {400, 404, 422} and isinstance(parameter, str) and parameter in CONFIG_PARAMS
    ):
        code = MLErrorCode.PROVIDER_CONFIG_ERROR
    elif statuses & {408, 504}:
        code = MLErrorCode.TIMEOUT
    elif 429 in statuses or "rate_limit_exceeded" in signals:
        return MLServiceError(
            MLErrorCode.RATE_LIMITED, retry_after_seconds=retry_after_seconds(retry_after)
        )
    elif any(code >= 500 for code in statuses) or signals & {"server_error", "overloaded"}:
        code = MLErrorCode.UNAVAILABLE
    else:
        code = MLErrorCode.INVALID_RESPONSE
    return MLServiceError(code)


def response_text(body: dict[str, Any]) -> str:
    status = body.get("status")
    if status == "incomplete":
        details = body.get("incomplete_details")
        reason = details.get("reason") if isinstance(details, dict) else None
        if reason == "max_output_tokens":
            raise MLServiceError(MLErrorCode.OUTPUT_TRUNCATED)
        if reason == "content_filter":
            raise MLServiceError(MLErrorCode.POLICY_REFUSAL)
    output = body.get("output")
    if status != "completed" or not isinstance(output, list):
        raise MLServiceError(MLErrorCode.INVALID_RESPONSE)

    texts = []
    for item in output:
        if not isinstance(item, dict):
            raise MLServiceError(MLErrorCode.INVALID_RESPONSE)
        if item.get("type") == "reasoning":
            continue
        if (
            item.get("type") != "message"
            or item.get("role") != "assistant"
            or item.get("status", "completed") != "completed"
            or not isinstance(item.get("content"), list)
        ):
            raise MLServiceError(MLErrorCode.INVALID_RESPONSE)
        for part in item["content"]:
            if not isinstance(part, dict):
                raise MLServiceError(MLErrorCode.INVALID_RESPONSE)
            if part.get("type") == "refusal":
                raise MLServiceError(MLErrorCode.POLICY_REFUSAL)
            if part.get("type") != "output_text" or not isinstance(part.get("text"), str):
                raise MLServiceError(MLErrorCode.INVALID_RESPONSE)
            if item.get("phase") != "commentary":
                texts.append(part["text"])
    content = "".join(texts)
    if not content.strip():
        raise MLServiceError(MLErrorCode.EMPTY_RESPONSE)
    return content


class OpenAIClient:
    """Direct Responses API transport with the existing request budget and usage accounting."""

    def __init__(self, http: httpx.AsyncClient, settings: Settings) -> None:
        self.http = http
        self.settings = settings

    async def complete(
        self,
        *,
        messages: list[dict[str, str]],
        response_model: type[BaseModel],
        context: GenerationContext,
    ) -> str:
        key = self.settings.openai_api_key.get_secret_value().strip()
        if not key:
            raise ProviderNotConfigured()
        output_budget = (
            self.settings.openai_interviewer_max_output_tokens
            if context.operation == "interviewer"
            else self.settings.openai_evaluator_max_output_tokens
        )
        payload = responses_payload(
            self.settings.openai_model,
            messages,
            response_model,
            output_budget,
            self.settings.openai_reasoning_effort,
        )
        timeout = min(context.remaining(), self.settings.openai_timeout_seconds)
        metadata = context.usage.start_attempt()
        try:
            response = await self.http.post(
                f"{str(self.settings.openai_base_url).rstrip('/')}/responses",
                headers={"Authorization": f"Bearer {key}"},
                json=payload,
                timeout=timeout,
            )
        except httpx.TimeoutException:
            raise MLServiceError(MLErrorCode.TIMEOUT) from None
        except (httpx.RemoteProtocolError, httpx.DecodingError):
            raise MLServiceError(MLErrorCode.INVALID_RESPONSE) from None
        except httpx.UnsupportedProtocol:
            raise MLServiceError(MLErrorCode.PROVIDER_CONFIG_ERROR) from None
        except httpx.RequestError:
            raise MLServiceError(MLErrorCode.UNAVAILABLE) from None
        metadata.http_status = response.status_code
        try:
            body = response.json()
        except (ValueError, UnicodeError):
            body = None
        metadata.record_usage(body)
        error = body.get("error") if isinstance(body, dict) else None
        if not response.is_success or error is not None:
            metadata.upstream_status = upstream_status(error)
            raise upstream_error(response.status_code, error, response.headers.get("Retry-After"))
        if not isinstance(body, dict):
            raise MLServiceError(MLErrorCode.INVALID_RESPONSE)
        try:
            content = response_text(body)
        except MLServiceError as exc:
            metadata.finish_reason = {
                MLErrorCode.OUTPUT_TRUNCATED: "length",
                MLErrorCode.POLICY_REFUSAL: "content_filter",
                MLErrorCode.EMPTY_RESPONSE: "stop",
            }.get(exc.code)
            raise
        metadata.finish_reason = "stop"
        return content
