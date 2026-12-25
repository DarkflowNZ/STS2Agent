"""Thread-safe HTTP/1.1 keep-alive connection pool for loopback reads.

Used by `Sts2Client` for non-action requests when `urllib.request.urlopen` has not been
monkeypatched by tests. Falls back seamlessly to `urlopen` when patched, for non-HTTP URLs,
or for action POSTs (so action replay safety contracts stay strictly bound to `urllib`).
"""

from __future__ import annotations

import http.client
import io
import threading
from typing import Any
from urllib import error, parse as url_parse, request

_DEFAULT_URLOPEN = request.urlopen
_STALE_CONN_EXCEPTIONS = (http.client.RemoteDisconnected, ConnectionResetError, BrokenPipeError)


class _PooledResponse:
    """Minimal context-manager response matching the subset `Sts2Client._request` reads."""

    def __init__(self, body: bytes) -> None:
        self._body = body

    def __enter__(self) -> _PooledResponse:
        return self

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> bool:
        return False

    def read(self) -> bytes:
        return self._body


class KeepAlivePool:
    """Single reusable HTTP/1.1 connection per client instance for loopback reads."""

    def __init__(self, base_url: str) -> None:
        parsed = url_parse.urlsplit(base_url)
        self._scheme = parsed.scheme.lower()
        self._netloc = parsed.netloc
        self._host = parsed.hostname or ""
        self._port = parsed.port or (80 if self._scheme == "http" else 443)
        self._base_prefix = parsed.path.rstrip("/")
        self._lock = threading.Lock()
        self._conn: http.client.HTTPConnection | None = None

    def supports(self, url: str) -> bool:
        if self._scheme != "http" or not self._host:
            return False
        parsed = url_parse.urlsplit(url)
        return parsed.scheme.lower() == "http" and parsed.netloc == self._netloc

    def close(self) -> None:
        with self._lock:
            self._close_unlocked()

    def _close_unlocked(self) -> None:
        if self._conn is not None:
            try:
                self._conn.close()
            except OSError:
                pass
            self._conn = None

    def request(
        self,
        method: str,
        url: str,
        body: bytes | None,
        headers: dict[str, str],
        timeout: float,
    ) -> _PooledResponse:
        parsed = url_parse.urlsplit(url)
        target = parsed.path or "/"
        if parsed.query:
            target = f"{target}?{parsed.query}"

        req_headers = dict(headers)
        req_headers.setdefault("Connection", "keep-alive")
        if body is not None:
            req_headers.setdefault("Content-Length", str(len(body)))

        with self._lock:
            for attempt in range(2):
                reused = self._conn is not None
                if self._conn is None:
                    self._conn = http.client.HTTPConnection(self._host, self._port, timeout=timeout)
                else:
                    self._conn.timeout = timeout
                    if self._conn.sock is not None:
                        try:
                            self._conn.sock.settimeout(timeout)
                        except OSError:
                            pass
                try:
                    self._conn.request(method, target, body=body, headers=req_headers)
                    resp = self._conn.getresponse()
                    data = resp.read()
                    status = resp.status
                    reason = resp.reason
                    resp_headers = resp.headers
                    if resp.will_close:
                        self._close_unlocked()
                    if status >= 400:
                        raise error.HTTPError(url, status, reason, resp_headers, io.BytesIO(data))
                    return _PooledResponse(data)
                except _STALE_CONN_EXCEPTIONS as exc:
                    self._close_unlocked()
                    if reused and attempt == 0:
                        continue
                    raise error.URLError(exc) from exc
                except OSError as exc:
                    self._close_unlocked()
                    raise error.URLError(exc) from exc
                except http.client.HTTPException:
                    self._close_unlocked()
                    raise

        raise AssertionError("unreachable")


def open_pooled_or_urlopen(
    pool: KeepAlivePool,
    http_request: request.Request,
    method: str,
    body: bytes | None,
    headers: dict[str, str],
    timeout: float,
    urlopen_fn: Any,
    *,
    action_post: bool = False,
) -> Any:
    """Use `pool` for unpatched non-action HTTP reads, otherwise delegate to `urlopen_fn`."""
    if action_post or method.upper() not in {"GET", "HEAD"} or urlopen_fn is not _DEFAULT_URLOPEN or not pool.supports(http_request.full_url):
        return urlopen_fn(http_request, timeout=timeout)
    return pool.request(method, http_request.full_url, body, headers, timeout)
