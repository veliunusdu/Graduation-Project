from pydantic import SecretStr
import pytest

from web_search.service import WebSearchError, WebSearchRequest, search_web


def test_tavily_search_uses_basic_depth_and_returns_safe_sources(monkeypatch):
    captured = {}

    class Client:
        def __init__(self, **kwargs):
            captured["client"] = kwargs

        def search(self, **kwargs):
            captured["search"] = kwargs
            return {
                "results": [
                    {
                        "title": "Trusted result",
                        "url": "https://example.edu/lesson",
                        "content": "A concise lesson excerpt.",
                        "score": 0.91,
                    },
                    {
                        "title": "Unsafe result",
                        "url": "file:///etc/passwd",
                        "content": "Must not be returned.",
                        "score": 0.99,
                    },
                ]
            }

    monkeypatch.setattr("web_search.service.TavilyClient", Client)
    monkeypatch.setattr("web_search.service.settings.WEB_SEARCH_PROVIDER", "tavily")
    monkeypatch.setattr(
        "web_search.service.settings.WEB_SEARCH_API_KEY", SecretStr("tvly-test")
    )
    result = search_web(WebSearchRequest(query="  Python   loops  "))

    assert captured["client"]["api_key"] == "tvly-test"
    assert captured["search"]["query"] == "Python loops"
    assert captured["search"]["search_depth"] == "basic"
    assert captured["search"]["include_raw_content"] is False
    assert len(result.results) == 1
    assert result.results[0].source_type == "web"
    assert str(result.results[0].url) == "https://example.edu/lesson"


def test_web_search_requires_enabled_provider(monkeypatch):
    monkeypatch.setattr("web_search.service.settings.WEB_SEARCH_PROVIDER", "disabled")
    with pytest.raises(WebSearchError, match="not configured"):
        search_web(WebSearchRequest(query="Python loops"))


def test_provider_failure_does_not_expose_details(monkeypatch):
    class Client:
        def __init__(self, **kwargs):
            pass

        def search(self, **kwargs):
            raise RuntimeError("private provider detail")

    monkeypatch.setattr("web_search.service.TavilyClient", Client)
    monkeypatch.setattr("web_search.service.settings.WEB_SEARCH_PROVIDER", "tavily")
    monkeypatch.setattr(
        "web_search.service.settings.WEB_SEARCH_API_KEY", SecretStr("tvly-test")
    )
    with pytest.raises(WebSearchError) as error:
        search_web(WebSearchRequest(query="Python loops"))
    assert "private provider detail" not in str(error.value)
