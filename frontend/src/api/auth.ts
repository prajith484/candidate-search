import { apiRequest } from './client';

export interface AuthResponse {
  token: string;
  expiresIn: number;
  refreshToken: string;
}

export interface RegisterResponse {
  id: number;
  email: string;
}

export function registerAccount(input: { email: string; password: string; inviteCode: string }): Promise<RegisterResponse> {
  return apiRequest<RegisterResponse>('/api/auth/register', { method: 'POST', body: input });
}

export function loginAccount(input: { email: string; password: string }): Promise<AuthResponse> {
  return apiRequest<AuthResponse>('/api/auth/login', { method: 'POST', body: input });
}

export async function logoutAccount(refreshToken: string | null): Promise<void> {
  if (!refreshToken) return;
  try {
    await apiRequest<void>('/api/auth/logout', { method: 'POST', body: { refreshToken } });
  } catch {
    // Logout is local first: even if the server cannot be reached, the browser session is cleared.
  }
}
