from __future__ import annotations

import argparse
import asyncio
import hmac
import ipaddress
import logging
import os
from dataclasses import dataclass
from urllib.parse import urlsplit

import uvicorn
from fastmcp import FastMCP
from fastmcp.server.auth import AccessToken, StaticTokenVerifier
from starlette.middleware.base import BaseHTTPMiddleware
from starlette.requests import Request
from starlette.responses import JSONResponse

from .client import Sts2ApiError, Sts2Client
from .server import create_server

logger = logging.getLogger("sts2_mcp.network")


@dataclass(frozen=True, slots=True)
class NetworkServerConfig:
    host: str = "127.0.0.1"
    port: int = 8765
    transport: str = "streamable-http"
    path: str = "/mcp"
    tool_profile: str = "guided"
    api_base_url: str | None = None
    bearer_token: str = ""
    log_level: str = "info"
    json_response: bool = False
    stateless_http: bool = False
    allow_insecure: bool = False

    @property
    def auth_enabled(self) -> bool:
        return bool(self.bearer_token)


def _env_flag(name: str, default: bool = False) -> bool:
    value = os.getenv(name, "")
    if not value:
        return default
    return value.strip().lower() in {"1", "true", "yes", "on"}


def exposure_error(config: NetworkServerConfig) -> str | None:
    """Why this host/token pair may not be served, or None when it may.

    One definition for both entry points: the command line (`parse_args`) and a caller that builds a
    `NetworkServerConfig` itself and runs it (`run_network_server_async`).
    """
    if config.auth_enabled or config.allow_insecure or _is_loopback_host(config.host):
        return None
    return (
        f"refusing to listen on {config.host} without a bearer token: anyone who can reach the "
        "port could play the game. Set --bearer-token (or STS2_NETWORK_BEARER_TOKEN), bind a "
        "loopback host, or pass --allow-insecure to accept the risk."
    )


def _is_loopback_host(host: str) -> bool:
    """True when binding `host` keeps the server reachable from this machine only."""
    value = (host or "").strip().strip("[]").lower()
    if value == "localhost":
        return True
    try:
        return ipaddress.ip_address(value).is_loopback
    except ValueError:
        return False


def _normalize_path(path: str) -> str:
    stripped = (path or "").strip()
    if not stripped:
        return "/mcp"
    return "/" + stripped.strip("/")


class _ConstantTimeTokenVerifier(StaticTokenVerifier):
    """Static bearer token verifier using `hmac.compare_digest` instead of dict lookup."""

    def __init__(self, expected_token: str) -> None:
        super().__init__(
            tokens={
                expected_token: {
                    "client_id": "sts2-network-client",
                    "scopes": [],
                }
            }
        )
        self._expected_bytes = expected_token.encode("utf-8")

    async def verify_token(self, token: str) -> AccessToken | None:
        if not token or not hmac.compare_digest(token.encode("utf-8"), self._expected_bytes):
            return None
        return await super().verify_token(token)


def _build_auth_provider(config: NetworkServerConfig) -> StaticTokenVerifier | None:
    if not config.auth_enabled:
        return None
    return _ConstantTimeTokenVerifier(config.bearer_token)


def _is_trusted_host_header(host_header: str, expected_port: int) -> bool:
    raw = (host_header or "").strip()
    if not raw or any(ch in raw for ch in ("/", "\\", "@", " ", "\t", "\r", "\n")):
        return False
    parsed = urlsplit(f"http://{raw}")
    if not parsed.hostname or not _is_loopback_host(parsed.hostname):
        return False
    try:
        port = parsed.port
    except ValueError:
        return False
    return port is None or port == expected_port


def _is_loopback_origin(origin_header: str) -> bool:
    parsed = urlsplit((origin_header or "").strip())
    if parsed.scheme.lower() not in {"http", "https"} or not parsed.hostname:
        return False
    return _is_loopback_host(parsed.hostname)


def _install_local_origin_guard(app: object, port: int) -> None:
    """Block DNS-rebinding and cross-origin browser requests when auth is disabled."""

    async def guard_middleware(request: Request, call_next: object):
        host = request.headers.get("host", "")
        if not host or not _is_trusted_host_header(host, port):
            return JSONResponse({"ok": False, "error": "untrusted_host"}, status_code=403)
        sec_fetch_site = request.headers.get("sec-fetch-site", "").strip().lower()
        if sec_fetch_site and sec_fetch_site not in {"same-origin", "none"}:
            return JSONResponse({"ok": False, "error": "cross_origin_denied"}, status_code=403)
        origin = request.headers.get("origin", "").strip()
        if origin and not _is_loopback_origin(origin):
            return JSONResponse({"ok": False, "error": "cross_origin_denied"}, status_code=403)
        return await call_next(request)  # type: ignore[misc]

    app.add_middleware(BaseHTTPMiddleware, dispatch=guard_middleware)  # type: ignore[attr-defined]


def create_network_app(
    config: NetworkServerConfig,
) -> tuple[FastMCP, Sts2Client, object]:
    problem = exposure_error(config)
    if problem is not None:
        raise ValueError(problem)
    client = Sts2Client(base_url=config.api_base_url)
    health_client = Sts2Client(
        base_url=client.base_url,
        read_timeout=1.5,
        action_timeout=1.5,
        max_retries=0,
    )
    server = create_server(client=client, tool_profile=config.tool_profile)
    server.auth = _build_auth_provider(config)
    app = server.http_app(
        path=config.path,
        transport=config.transport,
        json_response=config.json_response,
        stateless_http=config.stateless_http,
    )
    if not config.auth_enabled:
        _install_local_origin_guard(app, config.port)

    def request_is_authorized(request: Request | None) -> bool:
        """Whether the caller may see internals: always when auth is off, else only with the token."""
        if not config.auth_enabled:
            return True
        header = request.headers.get("authorization", "") if request is not None else ""
        scheme, _, presented = header.partition(" ")
        return scheme.lower() == "bearer" and hmac.compare_digest(
            presented.strip().encode("utf-8"), config.bearer_token.encode("utf-8")
        )

    async def root_endpoint(request: Request) -> JSONResponse:
        if config.auth_enabled and not request_is_authorized(request):
            return JSONResponse(
                {
                    "ok": True,
                    "service": "sts2-network-mcp",
                    "auth_enabled": True,
                }
            )
        return JSONResponse(
            {
                "ok": True,
                "service": "sts2-network-mcp",
                "transport": config.transport,
                "mcp_path": config.path,
                "healthz_path": "/healthz",
                "auth_enabled": config.auth_enabled,
                "tool_profile": config.tool_profile,
            }
        )

    async def healthz_endpoint(request: Request) -> JSONResponse:
        # The route sits outside the MCP auth layer so a load balancer can probe it. An anonymous
        # caller therefore gets the reachability verdict only: no upstream address, error text or
        # mod health body, which describe the player's machine.
        detailed = request_is_authorized(request)
        payload: dict[str, object] = {"ok": True, "service": "sts2-network-mcp"}
        if detailed:
            payload.update(
                {
                    "transport": config.transport,
                    "mcp_path": config.path,
                    "auth_enabled": config.auth_enabled,
                    "tool_profile": config.tool_profile,
                    "api_base_url": client.base_url,
                }
            )
        try:
            health = await asyncio.to_thread(health_client.get_health)
            if detailed:
                payload["sts2"] = health
            return JSONResponse(payload, status_code=200)
        except Sts2ApiError as exc:
            payload["ok"] = False
            if detailed:
                payload["error"] = {
                    "type": "sts2_api_error",
                    "status_code": exc.status_code,
                    "code": exc.code,
                    "message": exc.message,
                    "details": exc.details,
                    "retryable": exc.retryable,
                }
            return JSONResponse(payload, status_code=503)
        except Exception as exc:  # pragma: no cover - defensive wrapper
            payload["ok"] = False
            if detailed:
                payload["error"] = {
                    "type": exc.__class__.__name__,
                    "message": str(exc),
                }
            return JSONResponse(payload, status_code=500)

    app.add_route("/", root_endpoint, methods=["GET"])
    app.add_route("/healthz", healthz_endpoint, methods=["GET"])
    return server, client, app


async def run_network_server_async(config: NetworkServerConfig) -> None:
    problem = exposure_error(config)
    if problem is not None:
        raise ValueError(problem)
    _, client, app = create_network_app(config)
    logger.info(
        "Starting STS2 network MCP server on http://%s:%d%s transport=%s auth=%s api=%s",
        config.host,
        config.port,
        config.path,
        config.transport,
        "enabled" if config.auth_enabled else "disabled",
        client.base_url,
    )
    uvicorn_config = uvicorn.Config(
        app,
        host=config.host,
        port=config.port,
        timeout_graceful_shutdown=0,
        lifespan="on",
        ws="websockets-sansio",
        log_level=config.log_level.lower(),
    )
    server = uvicorn.Server(uvicorn_config)
    await server.serve()


def parse_args(argv: list[str] | None = None) -> NetworkServerConfig:
    parser = argparse.ArgumentParser(
        description="Expose the local STS2 MCP server over HTTP for remote clients."
    )
    parser.add_argument("--host", default=os.getenv("STS2_NETWORK_HOST", "127.0.0.1"))
    parser.add_argument(
        "--port",
        type=int,
        default=int(os.getenv("STS2_NETWORK_PORT", "8765")),
    )
    parser.add_argument(
        "--transport",
        choices=("streamable-http", "http", "sse"),
        default=os.getenv("STS2_NETWORK_TRANSPORT", "streamable-http"),
    )
    parser.add_argument(
        "--path",
        default=os.getenv("STS2_NETWORK_PATH", "/mcp"),
    )
    parser.add_argument(
        "--tool-profile",
        default=os.getenv("STS2_MCP_TOOL_PROFILE", "guided"),
    )
    parser.add_argument(
        "--api-base-url",
        default=os.getenv("STS2_API_BASE_URL"),
    )
    parser.add_argument(
        "--bearer-token",
        default=os.getenv("STS2_NETWORK_BEARER_TOKEN", ""),
    )
    parser.add_argument(
        "--allow-insecure",
        action="store_true",
        default=_env_flag("STS2_NETWORK_ALLOW_INSECURE", False),
        help="Allow a non-loopback --host without a bearer token (anyone who can reach the port controls the game).",
    )
    parser.add_argument(
        "--log-level",
        default=os.getenv("STS2_NETWORK_LOG_LEVEL", "info"),
    )
    parser.add_argument(
        "--json-response",
        action="store_true",
        default=_env_flag("STS2_NETWORK_JSON_RESPONSE", False),
    )
    parser.add_argument(
        "--stateless-http",
        action="store_true",
        default=_env_flag("STS2_NETWORK_STATELESS_HTTP", False),
    )
    args = parser.parse_args(argv)

    path = _normalize_path(args.path)
    if args.transport == "sse" and args.stateless_http:
        parser.error("SSE transport does not support --stateless-http")

    bearer_token = args.bearer_token.strip()
    # Uvicorn wants the bare address; accept the bracketed URL spelling of an IPv6 host.
    host = args.host.strip()
    if host.startswith("[") and host.endswith("]"):
        host = host[1:-1]
    problem = exposure_error(
        NetworkServerConfig(host=host, bearer_token=bearer_token, allow_insecure=bool(args.allow_insecure))
    )
    if problem is not None:
        parser.error(problem)

    return NetworkServerConfig(
        host=host,
        port=args.port,
        transport=args.transport,
        path=path,
        tool_profile=args.tool_profile,
        api_base_url=args.api_base_url,
        bearer_token=bearer_token,
        log_level=args.log_level,
        json_response=bool(args.json_response),
        stateless_http=bool(args.stateless_http),
        allow_insecure=bool(args.allow_insecure),
    )


def main(argv: list[str] | None = None) -> None:
    logging.basicConfig(level=logging.INFO)
    asyncio.run(run_network_server_async(parse_args(argv)))


if __name__ == "__main__":
    main()
