"""Run the unchanged Python reference with local provider endpoints for parity tests."""

import os

import httpx
import uvicorn

from app.main import app


class LocalProviderTransport(httpx.AsyncBaseTransport):
    def __init__(self):
        self.transport = httpx.AsyncHTTPTransport()
        self.base = httpx.URL(os.environ["ML_FIXTURE_PROVIDER"])

    async def handle_async_request(self, request):
        if request.url.host in {"openrouter.ai", "api.groq.com"}:
            request.url = request.url.copy_with(
                scheme=self.base.scheme, host=self.base.host, port=self.base.port
            )
            request.headers["host"] = self.base.netloc.decode()
        return await self.transport.handle_async_request(request)

    async def aclose(self):
        await self.transport.aclose()


original = httpx.AsyncClient


def local_client(*args, **kwargs):
    if kwargs.get("transport") is None:
        kwargs["transport"] = LocalProviderTransport()
    kwargs["trust_env"] = False
    return original(*args, **kwargs)


httpx.AsyncClient = local_client

if __name__ == "__main__":
    uvicorn.run(app, host="127.0.0.1", port=int(os.environ["ML_FIXTURE_PORT"]), access_log=False)
