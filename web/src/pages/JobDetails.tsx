import { Link, useParams } from 'react-router-dom';
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { api, ApiError, errorMessage, formatDate } from '../api';
import { PageTree } from '../components/PageTree';
import { StatusBadge } from '../components/StatusBadge';
import { isActive, type JobSummary } from '../types';

const JOB_POLL_MS = 1500;
const TREE_POLL_MS = 3000;

export function JobDetails() {
  const { jobId = '' } = useParams();
  const queryClient = useQueryClient();

  const jobQuery = useQuery({
    queryKey: ['job', jobId],
    queryFn: () => api.getJob(jobId),
    refetchInterval: (query) => (isActive(query.state.data?.status) ? JOB_POLL_MS : false),
  });
  const job = jobQuery.data;
  const active = isActive(job?.status);

  // The key changes from 'live' to 'final' when the job reaches a terminal status, which
  // triggers exactly one last fetch; the previous tree stays on screen meanwhile.
  const treeQuery = useQuery({
    queryKey: ['tree', jobId, active ? 'live' : 'final'],
    queryFn: () => api.getTree(jobId),
    enabled: job !== undefined,
    refetchInterval: job?.status === 'Running' ? TREE_POLL_MS : false,
    placeholderData: keepPreviousData,
  });

  const cancel = useMutation({
    mutationFn: () => api.cancelJob(jobId),
    onSuccess: (updated) => queryClient.setQueryData<JobSummary>(['job', jobId], updated),
    // e.g. 409 because the job finished in the meantime: refresh to show the real status.
    onError: () => queryClient.invalidateQueries({ queryKey: ['job', jobId] }),
  });

  if (jobQuery.isPending) return <p className="muted">Loading job...</p>;

  if (!job) {
    const notFound = jobQuery.error instanceof ApiError && jobQuery.error.status === 404;
    return (
      <section>
        <h1>Job Details</h1>
        <div className="error" role="alert">
          {notFound ? `Job not found: ${jobId}` : `Could not load job: ${errorMessage(jobQuery.error)}`}
        </div>
        <p>
          {!notFound && (
            <button type="button" onClick={() => jobQuery.refetch()}>
              Retry
            </button>
          )}{' '}
          <Link to="/history">Back to history</Link>
        </p>
      </section>
    );
  }

  const percent = job.pagesTotal > 0 ? Math.min(100, (job.pagesProcessed / job.pagesTotal) * 100) : 0;
  const root = treeQuery.data?.root ?? null;

  return (
    <section>
      <div className="title-row">
        <h1>Job Details</h1>
        {active && (
          <button type="button" className="danger" onClick={() => cancel.mutate()} disabled={cancel.isPending}>
            {cancel.isPending ? 'Canceling...' : 'Cancel job'}
          </button>
        )}
      </div>

      {jobQuery.error && (
        <div className="error" role="alert">
          Lost connection while refreshing: {errorMessage(jobQuery.error)}
        </div>
      )}
      {cancel.error && (
        <div className="error" role="alert">
          Could not cancel: {errorMessage(cancel.error)}
        </div>
      )}

      <div className="card">
        <dl className="details">
          <dt>Job ID</dt>
          <dd className="mono">{job.jobId}</dd>
          <dt>Input URL</dt>
          <dd>
            <a href={job.inputUrl} target="_blank" rel="noopener noreferrer">
              {job.inputUrl}
            </a>
          </dd>
          <dt>Status</dt>
          <dd>
            <StatusBadge status={job.status} />
          </dd>
          <dt>Limits</dt>
          <dd>
            max depth {job.maxDepth}, max pages {job.maxPages}
          </dd>
          <dt>Created</dt>
          <dd>{formatDate(job.createdAt)}</dd>
          <dt>Started</dt>
          <dd>{formatDate(job.startedAt)}</dd>
          <dt>Completed</dt>
          <dd>{formatDate(job.completedAt)}</dd>
          {job.failureReason && (
            <>
              <dt>Failure reason</dt>
              <dd className="error-text">{job.failureReason}</dd>
            </>
          )}
        </dl>

        <div className="progress-row">
          <progress value={percent} max={100} />
          <span>
            {job.pagesProcessed} / {job.pagesTotal} pages
          </span>
        </div>
      </div>

      <h2>
        Page tree {treeQuery.isFetching && root && <span className="muted small">refreshing...</span>}
      </h2>
      {treeQuery.error && (
        <div className="error" role="alert">
          Could not load the page tree: {errorMessage(treeQuery.error)}{' '}
          <button type="button" onClick={() => treeQuery.refetch()}>
            Retry
          </button>
        </div>
      )}
      {root ? (
        <div className="card">
          <PageTree key={job.jobId} jobId={job.jobId} root={root} />
        </div>
      ) : treeQuery.error ? null : treeQuery.isPending || treeQuery.isFetching ? (
        <p className="muted">Loading page tree...</p>
      ) : (
        <p className="muted">
          {active ? 'No pages yet. The tree will fill in as the crawl progresses.' : 'No pages were crawled for this job.'}
        </p>
      )}
    </section>
  );
}
