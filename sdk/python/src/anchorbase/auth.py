"""Sign-in for your app's users (``/v1/projects/{project}/auth``)."""

from __future__ import annotations

import base64
import json
import threading
import time
from dataclasses import asdict, dataclass
from typing import Any, Callable, Dict, List, Mapping, Optional
from urllib.parse import parse_qs

from ._core import AnchorbaseError, Core, Raw, Result

#: Refresh this many seconds before the access token ends.
MARGIN_SECONDS = 30


@dataclass
class Session:
    """A signed-in user's tokens. The refresh token changes every time it is used."""

    access_token: str
    refresh_token: str
    #: When the access token ends, in seconds since 1970.
    expires_at: int
    expires_in: int = 0
    token_type: str = "bearer"
    user: Optional[Dict[str, Any]] = None

    @classmethod
    def from_server(cls, body: Mapping[str, Any]) -> "Session":
        return cls(access_token=body["accessToken"], refresh_token=body["refreshToken"], expires_at=int(body.get("expiresAt") or 0),
                   expires_in=int(body.get("expiresIn") or 0), token_type=body.get("tokenType", "bearer"), user=body.get("user"))

    def to_dict(self) -> Dict[str, Any]:
        return asdict(self)


class _Mfa:
    """Authenticator-app codes (TOTP) for the signed-in user."""

    def __init__(self, auth: "AuthClient") -> None:
        self._auth = auth

    def enroll(self) -> Result:
        """Starts adding an authenticator: ``data`` has ``secret`` and ``uri`` (show it as a QR code)."""
        core = self._auth._core
        return core.request("POST", core.project_path("/auth/factors")).result()

    def confirm(self, code: str) -> Result:
        """Finishes adding it with a code from the app. The session moves up to the second factor."""
        core = self._auth._core
        return self._auth._signed_in(core.request("POST", core.project_path("/auth/factors/verify"), body={"code": code}))

    def unenroll(self) -> Result:
        core = self._auth._core
        return core.request("DELETE", core.project_path("/auth/factors")).result()


class AuthClient:
    """
    Sign-in for your app's users. Once someone signs in, every request carries their access token, refreshed shortly
    before it ends. ``data`` of a sign-in is ``{"user", "session"}``, or ``{"mfa_token"}`` when a second factor is needed.
    """

    def __init__(self, core: Core, *, auto_refresh: bool = True) -> None:
        self._core = core
        self._session: Optional[Session] = None
        self._auto_refresh = auto_refresh
        self._listeners: List[Callable[[str, Optional[Session]], None]] = []
        self._lock = threading.RLock()
        self.mfa = _Mfa(self)
        core.user_token = self._access_token

    # ------------------------------------------------------------ Session state

    @property
    def session(self) -> Optional[Session]:
        return self._session

    def _set(self, session: Optional[Session], event: Optional[str] = None) -> None:
        self._session = session
        if event:
            for listener in list(self._listeners):
                try:
                    listener(event, session)
                except Exception:  # noqa: BLE001 - a listener's mistake is its own.
                    pass

    def _access_token(self) -> Optional[str]:
        s = self._session
        if s is None:
            return None
        if self._auto_refresh and s.expires_at - MARGIN_SECONDS <= time.time():
            r = self.refresh_session()
            return r.data.access_token if r.data else None
        return s.access_token

    def on_auth_state_change(self, callback: Callable[[str, Optional[Session]], None]) -> Callable[[], None]:
        """Calls ``callback(event, session)`` on SIGNED_IN, SIGNED_OUT, TOKEN_REFRESHED and USER_UPDATED. Returns a function that stops it."""
        self._listeners.append(callback)
        return lambda: self._listeners.remove(callback) if callback in self._listeners else None

    def get_session(self) -> Optional[Session]:
        """The current session, refreshed first if it is about to end."""
        if self._session and self._auto_refresh and self._session.expires_at - MARGIN_SECONDS <= time.time():
            self.refresh_session()
        return self._session

    def set_session(self, access_token: str, refresh_token: str, expires_at: Optional[int] = None) -> Result:
        """Uses tokens you already have, for example from a sign-in link."""
        me = self._core.request("GET", self._core.project_path("/auth/user"), auth="none", headers={"Authorization": f"Bearer {access_token}"})
        if me.error:
            return me.result()
        session = Session(access_token=access_token, refresh_token=refresh_token,
                          expires_at=expires_at or _jwt_expiry(access_token) or int(time.time()) + 60, user=me.data)
        self._set(session, "SIGNED_IN")
        return Result(data={"user": me.data, "session": session}, status=200)

    def refresh_session(self, refresh_token: Optional[str] = None) -> Result:
        """Swaps the refresh token for new tokens. The old one stops working: using it again ends the session."""
        seen = self._session.refresh_token if self._session else None
        with self._lock:
            # Another thread refreshed while this one waited: use its tokens rather than spend the old one twice.
            if refresh_token is None and self._session and seen and self._session.refresh_token != seen:
                return Result(data=self._session, status=200)
            token = refresh_token or (self._session.refresh_token if self._session else None)
            if not token:
                return Result(error=AnchorbaseError("no_session", "No one is signed in.", 401), status=401)
            r = self._core.request("POST", self._core.project_path("/auth/token"), auth="key",
                                   body={"grantType": "refresh_token", "refreshToken": token})
            if r.error:
                if r.status in (401, 403) and refresh_token is None:
                    self._set(None, "SIGNED_OUT")
                return r.result()
            session = Session.from_server(r.data)
            self._set(session, "TOKEN_REFRESHED")
            return Result(data=session, status=r.status)

    # ------------------------------------------------------------ Signing in

    def _signed_in(self, r: Raw) -> Result:
        if r.error:
            return r.result()
        body = r.data or {}
        if isinstance(body, dict) and isinstance(body.get("accessToken"), str):
            session = Session.from_server(body)
            self._set(session, "SIGNED_IN")
            return Result(data={"user": session.user, "session": session}, status=r.status)
        if isinstance(body, dict) and body.get("mfaRequired"):
            return Result(data={"user": None, "session": None, "mfa_token": body.get("mfaToken")}, status=r.status)
        return Result(data={"user": body.get("user"), "session": None, "confirmation_sent": body.get("confirmationSent")}, status=r.status)

    def sign_up(self, email: str, password: str, *, data: Optional[Mapping[str, Any]] = None, redirect_to: Optional[str] = None) -> Result:
        """Makes an account. Signs in at once, unless the project wants the email confirmed first (``confirmation_sent``)."""
        body = {"email": email, "password": password, "data": data, "redirectTo": redirect_to}
        return self._signed_in(self._core.request("POST", self._core.project_path("/auth/signup"), auth="key", body=body))

    def sign_in_with_password(self, email: str, password: str) -> Result:
        """Signs in with email and password. A user with a second factor gets ``mfa_token`` instead of a session."""
        body = {"grantType": "password", "email": email, "password": password}
        return self._signed_in(self._core.request("POST", self._core.project_path("/auth/token"), auth="key", body=body))

    def sign_in_with_otp(self, email: str, *, redirect_to: Optional[str] = None, create_user: bool = True) -> Result:
        """Emails a sign-in link (a magic link)."""
        body = {"email": email, "redirectTo": redirect_to, "createUser": create_user}
        return self._core.request("POST", self._core.project_path("/auth/otp"), auth="key", body=body).result()

    def verify_otp(self, type: str, token: str) -> Result:
        """Signs in with the token from an emailed link. ``type`` is magiclink, signup, recovery or invite."""
        return self._signed_in(self._core.request("POST", self._core.project_path("/auth/verify"), auth="key", body={"type": type, "token": token}))

    def reset_password_for_email(self, email: str, *, redirect_to: Optional[str] = None) -> Result:
        """Emails a link to set a new password."""
        return self._core.request("POST", self._core.project_path("/auth/recover"), auth="key",
                                  body={"email": email, "redirectTo": redirect_to}).result()

    def verify_mfa(self, mfa_token: str, code: str) -> Result:
        """Finishes a sign-in that needs a second factor."""
        return self._signed_in(self._core.request("POST", self._core.project_path("/auth/mfa/verify"), auth="key",
                                                  body={"mfaToken": mfa_token, "code": code}))

    def sign_in_with_oauth(self, provider: str, *, redirect_to: Optional[str] = None) -> Result:
        """The address that starts sign-in with a provider. Send the user's browser there."""
        url = self._core.build_url(self._core.project_path("/auth/authorize"), {"provider": provider, "redirect_to": redirect_to})
        return Result(data={"url": url}, status=200)

    def get_session_from_url(self, url: str) -> Result:
        """Signs in with the tokens an emailed link or a provider puts in the address's fragment (``#access_token=…``)."""
        fragment = parse_qs(url.split("#", 1)[1] if "#" in url else "")
        if fragment.get("mfa_token"):
            return Result(data={"user": None, "session": None, "mfa_token": fragment["mfa_token"][0]}, status=200)
        access, refresh = fragment.get("access_token"), fragment.get("refresh_token")
        if not access or not refresh:
            return Result(error=AnchorbaseError("no_session", "The address has no tokens.", 400), status=400)
        expires_at = int(fragment["expires_at"][0]) if fragment.get("expires_at") else None
        return self.set_session(access[0], refresh[0], expires_at)

    def sign_out(self) -> Result:
        """Signs out: ends the session on the server too."""
        r = Result(status=204)
        if self._session:
            r = self._core.request("POST", self._core.project_path("/auth/logout")).result()
        self._set(None, "SIGNED_OUT")
        if r.error and r.error.status == 401:
            r = Result(status=r.status)
        return r

    # ------------------------------------------------------------ The signed-in user

    def get_user(self) -> Result:
        """The signed-in user, from the server."""
        if not self._access_token():
            return Result(error=AnchorbaseError("no_session", "No one is signed in.", 401), status=401)
        return self._core.request("GET", self._core.project_path("/auth/user")).result()

    def update_user(self, *, password: Optional[str] = None, data: Optional[Mapping[str, Any]] = None) -> Result:
        """Changes the signed-in user's password or their own data."""
        r = self._core.request("PUT", self._core.project_path("/auth/user"), body={"password": password, "data": data})
        if r.data and self._session:
            self._session.user = r.data
            self._set(self._session, "USER_UPDATED")
        return r.result()

    def get_settings(self) -> Result:
        """What the project's sign-in screen offers."""
        return self._core.request("GET", self._core.project_path("/auth/settings"), auth="none").result()


def _jwt_expiry(token: str) -> Optional[int]:
    try:
        part = token.split(".")[1]
        payload = json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))
        return int(payload["exp"])
    except Exception:  # noqa: BLE001
        return None
