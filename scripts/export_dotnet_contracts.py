"""Capture the reference service's internal schemas and prompts for the .NET port."""

import json
from pathlib import Path

from fastapi.openapi.docs import (
    get_redoc_html,
    get_swagger_ui_html,
    get_swagger_ui_oauth2_redirect_html,
)

from app.clients.openrouter import _output_format
from app.main import app
from app.prompts.evaluator import EVALUATOR_SYSTEM_PROMPT
from app.prompts.interviewer import INTERVIEWER_SYSTEM_PROMPT
from app.question_generation import prompts, rubric
from app.question_generation.contracts import Candidate, GenerationPlan, Review
from app.question_generation.settings import GenerationSettings
from app.schemas.evaluator import EvaluatorLLMResult
from app.schemas.interviewer import InterviewerLLMResult

ROOT = Path(__file__).resolve().parents[1] / "src/InterSim.Ml/Assets"


def write(name, value):
    (ROOT / f"{name}.json").write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n")


def main():
    ROOT.mkdir(parents=True, exist_ok=True)
    write("openapi", app.openapi())
    write(
        "casefold",
        {
            chr(code): chr(code).casefold()
            for code in range(0x110000)
            if chr(code).casefold() != chr(code)
        },
    )
    for name, response in (
        (
            "docs",
            get_swagger_ui_html(
                openapi_url="/openapi.json",
                title=f"{app.title} - Swagger UI",
                oauth2_redirect_url="/docs/oauth2-redirect",
            ),
        ),
        ("redoc", get_redoc_html(openapi_url="/openapi.json", title=f"{app.title} - ReDoc")),
        ("oauth2-redirect", get_swagger_ui_oauth2_redirect_html()),
    ):
        (ROOT / f"{name}.html").write_bytes(response.body)
    runtime = {}
    for operation, model, prompt in [
        ("interviewer", InterviewerLLMResult, INTERVIEWER_SYSTEM_PROMPT),
        ("evaluator", EvaluatorLLMResult, EVALUATOR_SYSTEM_PROMPT),
    ]:
        runtime[operation] = {"prompt": prompt, "schema": model.model_json_schema()}
        for model_slug in ("qwen/qwen3.5-27b", "deepseek/deepseek-v4.1-flash"):
            instruction, response_format = _output_format(model, model_slug)
            runtime[operation][model_slug] = {
                "instruction": instruction,
                "format": response_format,
            }
    write("interview", runtime)
    write(
        "questiongen",
        {
            "version": prompts.VERSION,
            "policy": GenerationSettings().model_dump(),
            "zero": rubric.ZERO,
            "partial": rubric.PARTIAL,
            "stages": {
                stage: {
                    "prompt": prompts.messages(stage, {})[0]["content"],
                    "schema": model.model_json_schema(),
                }
                for stage, model in [
                    ("plan", GenerationPlan),
                    ("write", Candidate),
                    ("review", Review),
                    ("distinct", Review),
                ]
            },
        },
    )


if __name__ == "__main__":
    main()
