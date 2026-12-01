from datetime import UTC, datetime
from urllib.parse import urlparse

from pydantic import BaseModel, ConfigDict, Field, HttpUrl
from tavily import TavilyClient

from config.settings import settings


class WebSearchError(RuntimeError):
    """A configured web search could not return a safe result."""


class WebSearchRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")
    query: str = Field(min_length=1, max_length=4000)


class WebSearchSource(BaseModel):
    model_config = ConfigDict(extra="forbid")
    source_type: str = "web"
    title: str = Field(min_length=1, max_length=300)
    url: HttpUrl
    text: str = Field(min_length=1, max_length=2000)
    score: float = Field(ge=0, le=1)
    retrieved_at: datetime


class WebSearchResponse(BaseModel):
    results: list[WebSearchSource] = Field(max_length=5)


def _safe_http_url(value: object) -> str | None:
    if not isinstance(value, str):
        return None
    parsed = urlparse(value)
    if parsed.scheme not in {"http", "https"} or not parsed.hostname:
        return None
    if parsed.username or parsed.password:
        return None
    return value


def search_web(request: WebSearchRequest) -> WebSearchResponse:
    if settings.WEB_SEARCH_PROVIDER != "tavily":
        raise WebSearchError("Web search is not configured.")
    if settings.WEB_SEARCH_API_KEY is None:
        raise WebSearchError("Web search is not configured.")

    query = " ".join(request.query.split())[:400]
    if not query:
        raise WebSearchError("Web search query is empty.")

    try:
        response = TavilyClient(
            api_key=settings.WEB_SEARCH_API_KEY.get_secret_value(),
            client_name="edupilot",
        ).search(
            query=query,
            search_depth="basic",
            max_results=settings.WEB_SEARCH_MAX_RESULTS,
            include_answer=False,
            include_raw_content=False,
            include_images=False,
            include_usage=True,
            timeout=settings.WEB_SEARCH_TIMEOUT_SECONDS,
        )
    except Exception as exc:
        # The endpoint deliberately hides provider and credential details.
        raise WebSearchError("Web search is temporarily unavailable.") from exc

    retrieved_at = datetime.now(UTC)
    results: list[WebSearchSource] = []
    for item in response.get("results", []):
        if not isinstance(item, dict):
            continue
        url = _safe_http_url(item.get("url"))
        title = str(item.get("title") or "").strip()[:300]
        text = str(item.get("content") or "").strip()[:2000]
        try:
            score = float(item.get("score", 0))
        except (TypeError, ValueError):
            continue
        if url is None or not title or not text or not 0 <= score <= 1:
            continue
        results.append(
            WebSearchSource(
                title=title,
                url=url,
                text=text,
                score=score,
                retrieved_at=retrieved_at,
            )
        )
    return WebSearchResponse(results=results)
