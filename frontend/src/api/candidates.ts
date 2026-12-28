import { apiRequest } from './client';

export interface CandidateSearchItem {
  id: number;
  name: string | null;
  age: number | null;
  gender: string | null;
  education: string | null;
  location: string | null;
  createdAt: string;
  lastLoginAt: string | null;
}

export interface CandidateSearchResponse {
  items: CandidateSearchItem[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
}

export function searchCandidates(params: URLSearchParams, signal?: AbortSignal): Promise<CandidateSearchResponse> {
  const query = params.toString();
  return apiRequest<CandidateSearchResponse>(`/api/candidates/search${query ? `?${query}` : ''}`, {
    auth: true,
    signal,
  });
}
