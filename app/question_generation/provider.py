"""Bounded direct Responses API transport for the generation engine."""

import asyncio
import json
from dataclasses import dataclass
from typing import Protocol

import httpx

from app.clients.openai import response_text, upstream_error
from app.errors import MLErrorCode, MLServiceError
from app.generation import token_count


class ProviderFailure(Exception):
    def __init__(self, code, *, retryable=True, no_charge=False):
        super().__init__(code)
        self.code, self.retryable, self.no_charge = code, retryable, no_charge


@dataclass(frozen=True)
class Completion:
    content: str
    cost_usd: float | None
    model: str
    finish_reason: str
    generation_id: str = ""
    input_tokens: int | None = None
    output_tokens: int | None = None


class Provider(Protocol):
    async def complete(self, request: dict, timeout: float) -> Completion: ...


class OpenAIProvider:
    def __init__(
        self,
        api_key: str,
        *,
        client: httpx.AsyncClient | None = None,
        base_url: str = "https://api.openai.com/v1",
    ):
        if not api_key or any(c.isspace() for c in api_key):
            raise ValueError("OpenAI credential missing or invalid")
        self._key = api_key
        self._client = client
        self._url = base_url.rstrip("/") + "/responses"

    async def complete(self, request, timeout):
        if self._client is not None:
            return await self._complete(self._client, request, timeout)
        async with httpx.AsyncClient() as client:
            return await self._complete(client, request, timeout)

    async def _complete(self, client, request, timeout):
        try:
            async with asyncio.timeout(timeout):
                async with client.stream(
                    "POST",
                    self._url,
                    headers={
                        "Authorization": "Bearer " + self._key,
                    },
                    json=request,
                    timeout=httpx.Timeout(timeout, connect=min(10, timeout)),
                ) as response:
                    if response.status_code not in {200, 429}:
                        code = response.status_code
                        raise ProviderFailure(
                            f"http_{code}",
                            retryable=code in {408, 500, 502, 503, 504},
                            no_charge=code in {400, 401, 402, 403, 404, 422, 429},
                        )
                    chunks, size = [], 0
                    async for chunk in response.aiter_bytes():
                        size += len(chunk)
                        if size > 2_000_000:
                            raise ProviderFailure("response_too_large")
                        chunks.append(chunk)
            raw = b"".join(chunks).decode("utf-8").replace(self._key, "[REDACTED]")
            if response.status_code == 429:
                try:
                    detail = json.loads(raw)
                except ValueError:
                    detail = None
                error = detail.get("error") if isinstance(detail, dict) else None
                quota = upstream_error(429, error, None).code == MLErrorCode.PROVIDER_QUOTA_EXCEEDED
                raise ProviderFailure("http_429", retryable=not quota, no_charge=True)
            data = json.loads(raw)
            if not isinstance(data, dict):
                raise ProviderFailure("provider_error")
            usage = data.get("usage")
            input_tokens = (
                token_count(usage.get("input_tokens")) if isinstance(usage, dict) else None
            )
            output_tokens = (
                token_count(usage.get("output_tokens")) if isinstance(usage, dict) else None
            )
            error = data.get("error")
            if error is not None:
                code = upstream_error(200, error, None).code
                if code in {
                    MLErrorCode.PROVIDER_AUTH_ERROR,
                    MLErrorCode.PROVIDER_CONFIG_ERROR,
                    MLErrorCode.PROVIDER_QUOTA_EXCEEDED,
                }:
                    raise ProviderFailure(code.value.lower(), retryable=False)
                content, finish = "", "error"
            else:
                try:
                    content, finish = response_text(data), "stop"
                except MLServiceError as exc:
                    content = ""
                    finish = {
                        MLErrorCode.OUTPUT_TRUNCATED: "length",
                        MLErrorCode.POLICY_REFUSAL: "content_filter",
                        MLErrorCode.EMPTY_RESPONSE: "empty",
                    }.get(exc.code, "invalid")
            model = data.get("model")
            if not isinstance(model, str) or not model.strip() or len(model) > 128:
                model = request["model"]
            generation_id = data.get("id")
            return Completion(
                content,
                None,
                model,
                finish,
                generation_id if isinstance(generation_id, str) else "",
                input_tokens,
                output_tokens,
            )
        except ProviderFailure:
            raise
        except (TimeoutError, httpx.TimeoutException):
            raise ProviderFailure("timeout_uncertain") from None
        except httpx.TransportError:
            raise ProviderFailure("transport_uncertain") from None
        except (ValueError, KeyError, IndexError, TypeError, UnicodeError):
            raise ProviderFailure("invalid_provider_response") from None


def parse_content(raw):
    def pairs(items):
        output = {}
        for key, value in items:
            if key in output:
                raise ValueError("duplicate JSON property")
            output[key] = value
        return output

    content = raw.strip()
    # Only syntactic, meaning-preserving normalization. Never coerce enums or missing fields.
    if content.startswith("```json\n") and content.endswith("\n```"):
        content = content[8:-4]
    return json.loads(
        content,
        object_pairs_hook=pairs,
        parse_constant=lambda _: (_ for _ in ()).throw(ValueError("nonfinite JSON")),
    )
