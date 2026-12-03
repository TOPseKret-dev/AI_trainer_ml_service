"""Server-owned limits. These never come from the admin's generation request."""

from decimal import Decimal
from typing import Annotated

from pydantic import BaseModel, ConfigDict, Field, model_validator


class ModelPolicy(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, allow_inf_nan=False)
    model: str = Field(min_length=3, max_length=128, pattern=r"^[a-zA-Z0-9][a-zA-Z0-9._-]*$")
    input_usd_per_million: float = Field(gt=0, le=100)
    output_usd_per_million: float = Field(gt=0, le=100)


class GenerationSettings(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, allow_inf_nan=False)
    planner: ModelPolicy = ModelPolicy(
        model="gpt-6.2-sol", input_usd_per_million=2.0, output_usd_per_million=10.0
    )
    writer: ModelPolicy = ModelPolicy(
        model="gpt-6-luna", input_usd_per_million=0.1, output_usd_per_million=0.5
    )
    fallback_writer: ModelPolicy = writer
    reviewer: ModelPolicy = planner
    plan_slots: bool = True
    semantic_deduplication: bool = True
    max_cost_usd: float = Field(default=1.0, gt=0, le=10)
    deadline_seconds: float = Field(default=900, gt=0, le=3600)
    call_timeout_seconds: float = Field(default=90, gt=0, le=300)
    max_rounds: Annotated[int, Field(strict=True, ge=1, le=3)] = 3
    attempts_per_stage: Annotated[int, Field(strict=True, ge=1, le=3)] = 2
    planner_tokens: Annotated[int, Field(strict=True, ge=1000, le=16384)] = 8192
    writer_tokens: Annotated[int, Field(strict=True, ge=1000, le=24576)] = 12288
    reviewer_tokens: Annotated[int, Field(strict=True, ge=1000, le=16384)] = 8192
    max_request_bytes: Annotated[int, Field(strict=True, ge=10000, le=300000)] = 180000

    @model_validator(mode="after")
    def independent(self):
        if self.reviewer.model in {self.writer.model, self.fallback_writer.model}:
            raise ValueError("reviewer must be a different model than both writers")
        return self


def standard_cost_upper_bound(policy: ModelPolicy, input_tokens: int, output_tokens: int):
    """Upper estimate at configured standard rates, including possible input cache writes."""
    input_multiplier = Decimal("2.5") if input_tokens > 272_000 else Decimal("1.25")
    output_multiplier = Decimal("1.5") if input_tokens > 272_000 else Decimal("1")
    return (
        Decimal(input_tokens) * Decimal(str(policy.input_usd_per_million)) * input_multiplier
        + Decimal(output_tokens) * Decimal(str(policy.output_usd_per_million)) * output_multiplier
    ) / Decimal(1_000_000)
