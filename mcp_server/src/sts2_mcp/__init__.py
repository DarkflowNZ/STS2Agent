"""STS2 MCP server package."""

from .client import Sts2ApiError, Sts2Client
from .handoff import Sts2HandoffService

__all__ = ["Sts2ApiError", "Sts2Client", "Sts2HandoffService", "create_server"]


def __getattr__(name: str):
    if name == "create_server":
        from .server import create_server

        return create_server
    raise AttributeError(f"module {__name__!r} has no attribute {name!r}")
