import { clearSession, getAccessToken, getRefreshToken, saveSession } from '../auth/session';

interface ErrorBody {
  message?: string;
  errors?: Record<string, string[]>;
  title?: string;
  detail?: string;
}

/** An error response from the API. `errors` holds field-level messages for 400/409 responses. */
export class ApiError extends Error {
  readonly status: number;
  readonly errors: Record<string, string[]>;

  constructor(status: number, message: string, errors: Record<string, string[]> = {}) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.errors = errors;
  }
}

/** The request never reached the API (offline, DNS failure, CORS, server down). */
export class NetworkError extends Error {
  constructor() {
    super('Could not reach the server. Check your connection and try again.');
    this.name = 'NetworkError';
  }
}

interface RequestOptions {
  method?: 'GET' | 'POST';
  body?: unknown;
  auth?: boolean;
  signal?: AbortSignal;
}

/**
 * Thin fetch wrapper around the API.
 *
 * For authenticated requests, a 401 triggers one refresh-token exchange and one retry.
 * If the refresh fails the stored session is cleared and an ApiError(401) is thrown so the
 * caller can send the user back to the login page.
 */
export async function apiRequest<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const { method = 'GET', body, auth = false, signal } = options;

  const response = await send(path, method, body, auth, signal);

  if (auth && response.status === 401) {
    const refreshed = await refreshSession();
    if (!refreshed) {
      clearSession();
      throw new ApiError(401, 'Your session has expired. Please log in again.');
    }

    const retry = await send(path, method, body, auth, signal);
    if (retry.status === 401) {
      clearSession();
      throw new ApiError(401, 'Your session has expired. Please log in again.');
    }
    if (!retry.ok) throw await toApiError(retry);
    return parseBody<T>(retry);
  }

  if (!response.ok) throw await toApiError(response);
  return parseBody<T>(response);
}

async function send(path: string, method: string, body: unknown, auth: boolean, signal?: AbortSignal): Promise<Response> {
  const headers: Record<string, string> = {};
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  if (auth) {
    const token = getAccessToken();
    if (token) headers.Authorization = `Bearer ${token}`;
  }

  try {
    return await fetch(path, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      signal,
    });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error;
    throw new NetworkError();
  }
}

async function parseBody<T>(response: Response): Promise<T> {
  if (response.status === 204) return undefined as T;
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

async function toApiError(response: Response): Promise<ApiError> {
  let body: ErrorBody | null = null;
  try {
    body = (await response.json()) as ErrorBody;
  } catch {
    body = null;
  }

  const fieldMessages = body?.errors ? Object.values(body.errors).flat() : [];
  const message =
    body?.message ??
    fieldMessages[0] ??
    body?.detail ??
    body?.title ??
    `Request failed with status ${response.status}.`;

  return new ApiError(response.status, message, body?.errors ?? {});
}

// Refresh tokens rotate and are single use. If two requests get a 401 at the same time they
// share one refresh call instead of racing each other and revoking the token twice.
let refreshInFlight: Promise<boolean> | null = null;

function refreshSession(): Promise<boolean> {
  if (!refreshInFlight) {
    refreshInFlight = doRefresh().finally(() => {
      refreshInFlight = null;
    });
  }
  return refreshInFlight;
}

async function doRefresh(): Promise<boolean> {
  const refreshToken = getRefreshToken();
  if (!refreshToken) return false;

  try {
    const response = await fetch('/api/auth/refresh', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ refreshToken }),
    });
    if (!response.ok) return false;

    const data = (await response.json()) as { token: string; refreshToken: string };
    saveSession({ accessToken: data.token, refreshToken: data.refreshToken });
    return true;
  } catch {
    return false;
  }
}
