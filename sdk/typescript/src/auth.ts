import { AnchorbaseError, Core, Result } from "./core.js";

/** One of your app's users. */
export interface User {
  id: string;
  email: string;
  confirmed: boolean;
  createdAt: string;
  lastSignInAt: string | null;
  disabled: boolean;
  mfa: boolean;
  providers: string[];
  metadata: Record<string, unknown> | null;
}

/** A signed-in user's tokens. The refresh token changes every time it is used. */
export interface Session {
  accessToken: string;
  tokenType: string;
  /** Seconds the access token lasts. */
  expiresIn: number;
  /** When the access token ends, in seconds since 1970. */
  expiresAt: number;
  refreshToken: string;
  user: User;
}

export type AuthEvent = "INITIAL_SESSION" | "SIGNED_IN" | "SIGNED_OUT" | "TOKEN_REFRESHED" | "USER_UPDATED" | "MFA_CHALLENGE";

/** Where the session is kept between page loads. `localStorage` fits; so does anything with these three methods. */
export interface SessionStorage {
  getItem(key: string): string | null | Promise<string | null>;
  setItem(key: string, value: string): void | Promise<void>;
  removeItem(key: string): void | Promise<void>;
}

export interface AuthOptions {
  /** Keep the session (default: true). */
  persistSession?: boolean;
  /** Where to keep it. Default: `localStorage` in a browser, memory elsewhere. */
  storage?: SessionStorage;
  /** The name it is kept under. Default: `anchorbase.auth.<project>`. */
  storageKey?: string;
  /** Refresh the access token shortly before it ends (default: true). */
  autoRefreshToken?: boolean;
}

export interface AuthData {
  user: User | null;
  session: Session | null;
  /** When the password was right but a second factor is needed: send it with the code to `verifyMfa`. */
  mfaToken?: string;
  /** After sign-up, when the user must confirm their email first. */
  confirmationSent?: boolean;
}

class MemoryStorage implements SessionStorage {
  private readonly items = new Map<string, string>();
  getItem(key: string) { return this.items.get(key) ?? null; }
  setItem(key: string, value: string) { this.items.set(key, value); }
  removeItem(key: string) { this.items.delete(key); }
}

/** `localStorage` in a browser; nothing elsewhere (some server runtimes have a `localStorage` that is not meant for this). */
function browserStorage(): SessionStorage | undefined {
  try {
    const g = globalThis as { window?: unknown; document?: unknown; localStorage?: SessionStorage };
    return g.window !== undefined && g.document !== undefined ? g.localStorage : undefined;
  } catch {
    return undefined;
  }
}

/** Refresh this many seconds before the access token ends. */
const MARGIN_SECONDS = 30;

/** Sign-in for your app's users (`/v1/projects/{project}/auth`). */
export class AuthClient {
  private session: Session | null = null;
  private loaded: Promise<void> | undefined;
  private refreshing: Promise<Result<Session>> | undefined;
  private readonly listeners = new Set<(event: AuthEvent, session: Session | null) => void>();
  private readonly storage: SessionStorage | null;
  private readonly autoRefresh: boolean;
  private readonly storageKeyOption: string | undefined;

  constructor(private readonly core: Core, options: AuthOptions = {}) {
    const persist = options.persistSession ?? true;
    this.storage = persist ? options.storage ?? browserStorage() ?? new MemoryStorage() : null;
    this.autoRefresh = options.autoRefreshToken ?? true;
    this.storageKeyOption = options.storageKey;
    core.userToken = () => this.accessToken();
  }

  // ---------------------------------------------------------------- Session state

  private async storageKey(): Promise<string> {
    return this.storageKeyOption ?? `anchorbase.auth.${await this.core.project()}`;
  }

  private load(): Promise<void> {
    this.loaded ??= (async () => {
      if (!this.storage) return;
      try {
        const raw = await this.storage.getItem(await this.storageKey());
        if (raw) this.session = JSON.parse(raw) as Session;
      } catch {
        this.session = null;
      }
    })();
    return this.loaded;
  }

  private async save(session: Session | null, event?: AuthEvent): Promise<void> {
    await this.load();
    this.session = session;
    if (this.storage) {
      const key = await this.storageKey();
      if (session) await this.storage.setItem(key, JSON.stringify(session));
      else await this.storage.removeItem(key);
    }
    if (event) this.emit(event, session);
  }

  private emit(event: AuthEvent, session: Session | null): void {
    for (const listener of this.listeners) {
      try { listener(event, session); } catch { /* A listener's mistake is its own. */ }
    }
  }

  /** The access token to send, refreshed first when it is about to end. Undefined when no one is signed in. */
  private async accessToken(): Promise<string | undefined> {
    await this.load();
    if (!this.session) return undefined;
    if (this.autoRefresh && this.session.expiresAt - MARGIN_SECONDS <= Date.now() / 1000) {
      const r = await this.refreshSession();
      return r.data?.accessToken;
    }
    return this.session.accessToken;
  }

  /** Calls `callback` on each sign-in, sign-out and refresh. It is called once at once with the current session. */
  onAuthStateChange(callback: (event: AuthEvent, session: Session | null) => void): { data: { subscription: { unsubscribe: () => void } } } {
    this.listeners.add(callback);
    void this.load().then(() => {
      if (this.listeners.has(callback)) {
        try { callback("INITIAL_SESSION", this.session); } catch { /* ignore */ }
      }
    }, () => undefined);
    return { data: { subscription: { unsubscribe: () => { this.listeners.delete(callback); } } } };
  }

  /** The current session, refreshed first if it is about to end. */
  async getSession(): Promise<Result<{ session: Session | null }>> {
    await this.load();
    if (this.session && this.autoRefresh && this.session.expiresAt - MARGIN_SECONDS <= Date.now() / 1000) {
      const r = await this.refreshSession();
      if (r.error) return { data: { session: null }, error: r.error, status: r.status };
    }
    return { data: { session: this.session }, error: null, status: 200 };
  }

  /** Uses tokens you already have, for example from a sign-in link. */
  async setSession(session: Pick<Session, "accessToken" | "refreshToken"> & Partial<Session>): Promise<Result<{ session: Session }>> {
    let full: Session = {
      tokenType: "bearer", expiresIn: 0, expiresAt: Math.floor(Date.now() / 1000) + 60, user: undefined as unknown as User, ...session,
    } as Session;
    if (!session.user) {
      const me = await this.core.request<User>("GET", await this.core.projectPath("/auth/user"), { auth: "none", headers: { authorization: `Bearer ${session.accessToken}` } });
      if (me.error) return { data: null, error: me.error, status: me.status };
      full = { ...full, user: me.data! };
    }
    if (!session.expiresAt) {
      const exp = jwtExpiry(session.accessToken);
      if (exp) full.expiresAt = exp;
    }
    await this.save(full, "SIGNED_IN");
    return { data: { session: full }, error: null, status: 200 };
  }

  /** Swaps the refresh token for new tokens. The old refresh token stops working: using it again ends the session. */
  refreshSession(refreshToken?: string): Promise<Result<Session>> {
    this.refreshing ??= (async () => {
      try {
        await this.load();
        const token = refreshToken ?? this.session?.refreshToken;
        if (!token) return { data: null, error: new AnchorbaseError("no_session", "No one is signed in.", 401), status: 401 };
        const r = await this.core.request<Session>("POST", await this.core.projectPath("/auth/token"),
          { auth: "key", body: { grantType: "refresh_token", refreshToken: token } });
        if (r.error) {
          if (r.status === 401 || r.status === 403) await this.save(null, "SIGNED_OUT");
          return { data: null, error: r.error, status: r.status };
        }
        await this.save(r.data, "TOKEN_REFRESHED");
        return { data: r.data, error: null, status: r.status };
      } finally {
        this.refreshing = undefined;
      }
    })();
    return this.refreshing;
  }

  // ---------------------------------------------------------------- Signing in

  private async signedIn(r: { data: unknown; error: AnchorbaseError | null; status: number }): Promise<Result<AuthData>> {
    if (r.error) return { data: { user: null, session: null }, error: r.error, status: r.status };
    const body = (r.data ?? {}) as Record<string, unknown>;
    if (typeof body.accessToken === "string") {
      const session = body as unknown as Session;
      await this.save(session, "SIGNED_IN");
      return { data: { user: session.user, session }, error: null, status: r.status };
    }
    if (body.mfaRequired) {
      this.emit("MFA_CHALLENGE", null);
      return { data: { user: null, session: null, mfaToken: body.mfaToken as string }, error: null, status: r.status };
    }
    return {
      data: { user: (body.user as User | null) ?? null, session: null, confirmationSent: body.confirmationSent as boolean | undefined },
      error: null, status: r.status,
    };
  }

  /** Makes an account. Signs in at once, unless the project wants the email confirmed first (`confirmationSent`). */
  async signUp(credentials: { email: string; password: string; data?: Record<string, unknown>; redirectTo?: string }): Promise<Result<AuthData>> {
    return this.signedIn(await this.core.request("POST", await this.core.projectPath("/auth/signup"), { auth: "key", body: credentials }));
  }

  /** Signs in with email and password. A user with a second factor gets `mfaToken` instead of a session. */
  async signInWithPassword(credentials: { email: string; password: string }): Promise<Result<AuthData>> {
    return this.signedIn(await this.core.request("POST", await this.core.projectPath("/auth/token"),
      { auth: "key", body: { grantType: "password", ...credentials } }));
  }

  /** Emails a sign-in link (a magic link). The link signs the user in and sends them to `redirectTo`. */
  async signInWithOtp(options: { email: string; redirectTo?: string; createUser?: boolean }): Promise<Result<{ sent: boolean }>> {
    const r = await this.core.request<{ sent: boolean }>("POST", await this.core.projectPath("/auth/otp"), { auth: "key", body: options });
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Signs in with the token from an emailed link (`type` is magiclink, signup, recovery or invite). */
  async verifyOtp(options: { type: "magiclink" | "signup" | "recovery" | "invite"; token: string }): Promise<Result<AuthData>> {
    return this.signedIn(await this.core.request("POST", await this.core.projectPath("/auth/verify"), { auth: "key", body: options }));
  }

  /** Emails a link to set a new password. */
  async resetPasswordForEmail(email: string, options: { redirectTo?: string } = {}): Promise<Result<{ sent: boolean }>> {
    const r = await this.core.request<{ sent: boolean }>("POST", await this.core.projectPath("/auth/recover"),
      { auth: "key", body: { email, redirectTo: options.redirectTo } });
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Finishes a sign-in that needs a second factor: the `mfaToken` from sign-in and the code from the user's app. */
  async verifyMfa(options: { mfaToken: string; code: string }): Promise<Result<AuthData>> {
    return this.signedIn(await this.core.request("POST", await this.core.projectPath("/auth/mfa/verify"), { auth: "key", body: options }));
  }

  /** The address that starts sign-in with a provider (google, github, microsoft, or an OpenID Connect provider's id). In a browser it goes there. */
  async signInWithOAuth(options: { provider: string; redirectTo?: string; skipBrowserRedirect?: boolean }): Promise<Result<{ url: string }>> {
    const url = this.core.buildUrl(await this.core.projectPath("/auth/authorize"), { provider: options.provider, redirect_to: options.redirectTo });
    const location = (globalThis as { location?: { assign(u: string): void } }).location;
    if (!options.skipBrowserRedirect && location) location.assign(url);
    return { data: { url }, error: null, status: 200 };
  }

  /**
   * Reads the tokens an emailed link or a provider puts in the address's fragment (`#access_token=…`) and signs in
   * with them. Pass the address, or leave it out in a browser.
   */
  async getSessionFromUrl(url?: string): Promise<Result<AuthData>> {
    const href = url ?? (globalThis as { location?: { href: string } }).location?.href ?? "";
    const fragment = new URLSearchParams(href.split("#")[1] ?? "");
    const mfaToken = fragment.get("mfa_token");
    if (mfaToken) return { data: { user: null, session: null, mfaToken }, error: null, status: 200 };
    const accessToken = fragment.get("access_token");
    const refreshToken = fragment.get("refresh_token");
    if (!accessToken || !refreshToken) return { data: null, error: new AnchorbaseError("no_session", "The address has no tokens.", 400), status: 400 };
    const r = await this.setSession({
      accessToken, refreshToken,
      expiresIn: Number(fragment.get("expires_in") ?? 0), expiresAt: Number(fragment.get("expires_at") ?? 0) || undefined,
    } as Session);
    if (r.error) return { data: null, error: r.error, status: r.status };
    return { data: { user: r.data!.session.user, session: r.data!.session }, error: null, status: 200 };
  }

  /** Signs out: ends the session on the server too. */
  async signOut(): Promise<Result<null>> {
    await this.load();
    let r: { error: AnchorbaseError | null; status: number } = { error: null, status: 204 };
    if (this.session) r = await this.core.request("POST", await this.core.projectPath("/auth/logout"));
    await this.save(null, "SIGNED_OUT");
    return { data: null, error: r.error?.status === 401 ? null : r.error, status: r.status };
  }

  // ---------------------------------------------------------------- The signed-in user

  /** The signed-in user, from the server. */
  async getUser(): Promise<Result<{ user: User }>> {
    if (!(await this.accessToken())) return { data: null, error: new AnchorbaseError("no_session", "No one is signed in.", 401), status: 401 };
    const r = await this.core.request<User>("GET", await this.core.projectPath("/auth/user"));
    return { data: r.data ? { user: r.data } : null, error: r.error, status: r.status };
  }

  /** Changes the signed-in user's password or their own data. */
  async updateUser(changes: { password?: string; data?: Record<string, unknown> }): Promise<Result<{ user: User }>> {
    const r = await this.core.request<User>("PUT", await this.core.projectPath("/auth/user"), { body: changes });
    if (r.data && this.session) await this.save({ ...this.session, user: r.data }, "USER_UPDATED");
    return { data: r.data ? { user: r.data } : null, error: r.error, status: r.status };
  }

  /** What the project's sign-in screen offers: sign-up, passwords, links, providers. */
  async getSettings(): Promise<Result<Record<string, unknown>>> {
    const r = await this.core.request<Record<string, unknown>>("GET", await this.core.projectPath("/auth/settings"), { auth: "none" });
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Authenticator-app codes (TOTP) for the signed-in user. */
  readonly mfa = {
    /** Starts adding an authenticator: show `uri` as a QR code, or `secret` to type in. */
    enroll: async (): Promise<Result<{ secret: string; uri: string }>> => {
      const r = await this.core.request<{ secret: string; uri: string }>("POST", await this.core.projectPath("/auth/factors"));
      return { data: r.data, error: r.error, status: r.status };
    },
    /** Finishes adding it with a code from the app. The session moves up to the second factor. */
    confirm: async (code: string): Promise<Result<AuthData>> =>
      this.signedIn(await this.core.request("POST", await this.core.projectPath("/auth/factors/verify"), { body: { code } })),
    /** Removes the authenticator. */
    unenroll: async (): Promise<Result<null>> => {
      const r = await this.core.request("DELETE", await this.core.projectPath("/auth/factors"));
      return { data: null, error: r.error, status: r.status };
    },
  };
}

/** The `exp` claim of a JWT, without checking it. */
function jwtExpiry(token: string): number | undefined {
  try {
    const part = token.split(".")[1].replace(/-/g, "+").replace(/_/g, "/");
    const json = JSON.parse(atob(part + "=".repeat((4 - (part.length % 4)) % 4))) as { exp?: number };
    return json.exp;
  } catch {
    return undefined;
  }
}
