// Tokens live in sessionStorage: they survive a page refresh in this tab but are gone when the tab closes.
const ACCESS_TOKEN_KEY = 'candidateSearch.accessToken';
const REFRESH_TOKEN_KEY = 'candidateSearch.refreshToken';

export interface StoredSession {
  accessToken: string;
  refreshToken: string;
}

export function saveSession(session: StoredSession): void {
  sessionStorage.setItem(ACCESS_TOKEN_KEY, session.accessToken);
  sessionStorage.setItem(REFRESH_TOKEN_KEY, session.refreshToken);
}

export function getAccessToken(): string | null {
  return sessionStorage.getItem(ACCESS_TOKEN_KEY);
}

export function getRefreshToken(): string | null {
  return sessionStorage.getItem(REFRESH_TOKEN_KEY);
}

export function hasSession(): boolean {
  return Boolean(getAccessToken());
}

export function clearSession(): void {
  sessionStorage.removeItem(ACCESS_TOKEN_KEY);
  sessionStorage.removeItem(REFRESH_TOKEN_KEY);
}
