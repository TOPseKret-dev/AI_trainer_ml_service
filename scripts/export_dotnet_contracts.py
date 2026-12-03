"""Capture the reference service's internal schemas and prompts for the .NET port."""

import json
from pathlib import Path

from fastapi.openapi.docs import (
    get_redoc_html,
    get_swagger_ui_html,
    get_swagger_ui_oauth2_redirect_html,
)

from app.clients.openai import _provider_schema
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


def operation_assets(prompt, model):
    schema = model.model_json_schema()
    return {"prompt": prompt, "schema": schema, "provider_schema": _provider_schema(schema)}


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
        runtime[operation] = operation_assets(prompt, model)
    write("interview", runtime)
    write(
        "questiongen",
        {
            "version": prompts.VERSION,
            "policy": GenerationSettings().model_dump(),
            "zero": rubric.ZERO,
            "partial": rubric.PARTIAL,
            "stages": {
                stage: operation_assets(prompts.messages(stage, {})[0]["content"], model)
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
