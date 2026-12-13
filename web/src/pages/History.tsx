import { Link, useSearchParams } from 'react-router-dom';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { api, errorMessage, formatDate } from '../api';
import { StatusBadge } from '../components/StatusBadge';
import { isActive } from '../types';

const PAGE_SIZE = 20;
const REFRESH_MS = 5000;

export function History() {
  const [searchParams, setSearchParams] = useSearchParams();
  const page = Math.max(1, Math.floor(Number(searchParams.get('page'))) || 1);

  const { data, isPending, isFetching, error, refetch } = useQuery({
    queryKey: ['jobs', page],
    queryFn: () => api.listJobs(page, PAGE_SIZE),
    placeholderData: keepPreviousData,
    // Keep statuses fresh while something on the page is still in progress.
    refetchInterval: (query) =>
      query.state.data?.items.some((j) => isActive(j.status)) ? REFRESH_MS : false,
  });

  const totalPages = data ? Math.max(1, Math.ceil(data.total / PAGE_SIZE)) : 1;
  const goTo = (p: number) => setSearchParams(p > 1 ? { page: String(p) } : {});

  return (
    <section>
      <h1>History</h1>

      {error && (
        <div className="error" role="alert">
          Could not load jobs: {errorMessage(error)}{' '}
          <button type="button" onClick={() => refetch()}>
            Retry
          </button>
        </div>
      )}

      {isPending ? (
        <p className="muted">Loading jobs...</p>
      ) : !data ? null : data.items.length === 0 ? (
        <p className="muted">
          {page > 1 ? 'No jobs on this page.' : 'No crawl jobs yet.'}{' '}
          {page > 1 ? (
            <button type="button" className="link-button" onClick={() => goTo(1)}>
              Back to first page
            </button>
          ) : (
            <Link to="/">Start one</Link>
          )}
        </p>
      ) : (
        <>
          <div className="card table-wrap">
            <table>
              <thead>
                <tr>
                  <th>Input URL</th>
                  <th>Status</th>
                  <th>Created</th>
                  <th>Started</th>
                  <th>Completed</th>
                  <th className="num">Pages</th>
                </tr>
              </thead>
              <tbody>
                {data.items.map((job) => (
                  <tr key={job.jobId}>
                    <td className="url-cell">
                      <Link to={`/jobs/${job.jobId}`} title={job.inputUrl}>
                        {job.inputUrl}
                      </Link>
                    </td>
                    <td>
                      <StatusBadge status={job.status} />
                    </td>
                    <td>{formatDate(job.createdAt)}</td>
                    <td>{formatDate(job.startedAt)}</td>
                    <td>{formatDate(job.completedAt)}</td>
                    <td className="num">
                      {job.pagesProcessed} / {job.pagesTotal}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>

          <div className="pagination">
            <button type="button" onClick={() => goTo(page - 1)} disabled={page <= 1 || isFetching}>
              Prev
            </button>
            <span>
              Page {page} of {totalPages} ({data.total} jobs)
            </span>
            <button type="button" onClick={() => goTo(page + 1)} disabled={page >= totalPages || isFetching}>
              Next
            </button>
          </div>
        </>
      )}
    </section>
  );
}
