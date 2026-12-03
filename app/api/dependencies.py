from fastapi import Request

from app.clients.openai import OpenAIClient


def get_openai_client(request: Request) -> OpenAIClient:
    return request.app.state.openai_client
