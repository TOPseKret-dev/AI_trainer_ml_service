from typing import Literal

from pydantic import AnyHttpUrl, Field, SecretStr
from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=".env", env_file_encoding="utf-8", extra="ignore")

    openai_api_key: SecretStr = SecretStr("")
    openai_base_url: AnyHttpUrl = AnyHttpUrl("https://api.openai.com/v1")
    openai_model: Literal["gpt-6.2-sol"] = "gpt-6.2-sol"
    openai_reasoning_effort: Literal["low", "medium", "high"] = "low"
    openai_interviewer_max_output_tokens: int = Field(default=4096, ge=256, le=128000)
    openai_evaluator_max_output_tokens: int = Field(default=12288, ge=512, le=128000)
    openai_timeout_seconds: float = Field(default=55, gt=0, allow_inf_nan=False)
    llm_request_timeout_seconds: float = Field(default=55, gt=0, le=55, allow_inf_nan=False)
