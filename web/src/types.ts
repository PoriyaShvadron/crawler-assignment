export type JobStatus = 'Pending' | 'Running' | 'Completed' | 'Failed' | 'Canceled';
export type PageStatus = 'Queued' | 'Crawled' | 'Failed' | 'Skipped' | 'Canceled';

export interface JobSummary {
  jobId: string;
  inputUrl: string;
  maxDepth: number;
  maxPages: number;
  status: JobStatus;
  failureReason: string | null;
  createdAt: string;
  startedAt: string | null;
  completedAt: string | null;
  pagesTotal: number;
  pagesProcessed: number;
}

export interface TreeNode {
  pageId: string;
  url: string;
  depth: number;
  status: PageStatus;
  httpStatus: number | null;
  error: string | null;
  totalLinks: number;
  internalLinks: number;
  /** 0..1 */
  domainLinkRatio: number;
  children: TreeNode[];
}

export interface JobTree {
  jobId: string;
  root: TreeNode | null;
}

export interface PageLink {
  url: string;
  isInternal: boolean;
}

export interface PageLinks {
  pageId: string;
  url: string;
  links: PageLink[];
}

export interface JobList {
  items: JobSummary[];
  page: number;
  pageSize: number;
  total: number;
}

export interface CreateJobRequest {
  url: string;
  maxDepth?: number;
}

export interface CreateJobResponse {
  jobId: string;
}

/** RFC 7807 problem details, as returned by the API on 4xx/5xx. */
export interface ProblemDetails {
  title?: string;
  detail?: string;
  errors?: Record<string, string[]>;
}

export function isActive(status: JobStatus | undefined): boolean {
  return status === 'Pending' || status === 'Running';
}
