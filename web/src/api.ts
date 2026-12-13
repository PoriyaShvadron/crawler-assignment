import type {
  CreateJobRequest,
  CreateJobResponse,
  JobList,
  JobSummary,
  JobTree,
  PageLinks,
  ProblemDetails,
} from './types';

export class ApiError extends Error {
  readonly status: number;
  /** Per-field validation messages from problem details `errors`, flattened. */
  readonly fieldErrors: string[];

  constructor(status: number, message: string, fieldErrors: string[] = []) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.fieldErrors = fieldErrors;
  }
}

async function toApiError(res: Response): Promise<ApiError> {
  let problem: ProblemDetails | null = null;
  try {
    problem = (await res.json()) as ProblemDetails;
  } catch {
    // Body is empty or not JSON (e.g. a proxy error page).
  }
  const message =
    problem?.detail || problem?.title || `Request failed (${res.status} ${res.statusText})`.trim();
  const fieldErrors = Object.values(problem?.errors ?? {}).flat();
  return new ApiError(res.status, message, fieldErrors);
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  let res: Response;
  try {
    res = await fetch(path, {
      ...init,
      headers: {
        Accept: 'application/json',
        ...(init?.body ? { 'Content-Type': 'application/json' } : {}),
      },
    });
  } catch {
    throw new ApiError(0, 'Cannot reach the server. Check that the API is running.');
  }
  if (!res.ok) throw await toApiError(res);
  return (await res.json()) as T;
}

const job = (jobId: string) => `/api/jobs/${encodeURIComponent(jobId)}`;

export const api = {
  createJob: (body: CreateJobRequest) =>
    request<CreateJobResponse>('/api/jobs', { method: 'POST', body: JSON.stringify(body) }),

  getJob: (jobId: string) => request<JobSummary>(job(jobId)),

  getTree: (jobId: string) => request<JobTree>(`${job(jobId)}/tree`),

  getPageLinks: (jobId: string, pageId: string) =>
    request<PageLinks>(`${job(jobId)}/pages/${encodeURIComponent(pageId)}/links`),

  listJobs: (page: number, pageSize: number) =>
    request<JobList>(`/api/jobs?page=${page}&pageSize=${pageSize}`),

  cancelJob: (jobId: string) => request<JobSummary>(`${job(jobId)}/cancel`, { method: 'POST' }),
};

export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : 'Unexpected error';
}

export function formatDate(iso: string | null): string {
  return iso ? new Date(iso).toLocaleString() : '-';
}
