import { useState, type FormEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import { useMutation } from '@tanstack/react-query';
import { api, ApiError } from '../api';

const MIN_DEPTH = 0;
const MAX_DEPTH = 5;
const DEFAULT_DEPTH = 2;

function validateUrl(value: string): string | null {
  if (!value) return 'URL is required.';
  try {
    const parsed = new URL(value);
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      return 'URL must start with http:// or https://.';
    }
    return null;
  } catch {
    return 'Enter a valid absolute URL, e.g. https://example.com.';
  }
}

function validateDepth(value: string): string | null {
  if (value === '') return null; // optional: server default applies
  const n = Number(value);
  if (!Number.isInteger(n) || n < MIN_DEPTH || n > MAX_DEPTH) {
    return `Max depth must be a whole number between ${MIN_DEPTH} and ${MAX_DEPTH}.`;
  }
  return null;
}

export function StartCrawl() {
  const navigate = useNavigate();
  const [url, setUrl] = useState('');
  const [maxDepth, setMaxDepth] = useState(String(DEFAULT_DEPTH));
  const [clientErrors, setClientErrors] = useState<string[]>([]);

  const createJob = useMutation({
    mutationFn: api.createJob,
    onSuccess: ({ jobId }) => navigate(`/jobs/${jobId}`),
  });

  function onSubmit(e: FormEvent) {
    e.preventDefault();
    const trimmedUrl = url.trim();
    const trimmedDepth = maxDepth.trim();
    const errors = [validateUrl(trimmedUrl), validateDepth(trimmedDepth)].filter(
      (m): m is string => m !== null,
    );
    setClientErrors(errors);
    if (errors.length > 0) return;
    createJob.mutate({
      url: trimmedUrl,
      ...(trimmedDepth === '' ? {} : { maxDepth: Number(trimmedDepth) }),
    });
  }

  const serverError = createJob.error;
  const serverFieldErrors = serverError instanceof ApiError ? serverError.fieldErrors : [];

  return (
    <section>
      <h1>Start Crawl</h1>
      <form className="card form" onSubmit={onSubmit} noValidate>
        <label>
          URL
          <input
            type="url"
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            placeholder="https://example.com"
            autoFocus
            required
          />
        </label>
        <label>
          Max depth <span className="muted">(optional, {MIN_DEPTH}-{MAX_DEPTH}, default {DEFAULT_DEPTH})</span>
          <input
            type="number"
            className="narrow"
            value={maxDepth}
            onChange={(e) => setMaxDepth(e.target.value)}
            min={MIN_DEPTH}
            max={MAX_DEPTH}
            step={1}
          />
        </label>

        {clientErrors.length > 0 && (
          <div className="error" role="alert">
            {clientErrors.map((m) => (
              <div key={m}>{m}</div>
            ))}
          </div>
        )}
        {clientErrors.length === 0 && serverError && (
          <div className="error" role="alert">
            <div>{serverError.message}</div>
            {serverFieldErrors.length > 0 && (
              <ul>
                {serverFieldErrors.map((m) => (
                  <li key={m}>{m}</li>
                ))}
              </ul>
            )}
          </div>
        )}

        <button type="submit" className="primary" disabled={createJob.isPending}>
          {createJob.isPending ? 'Starting...' : 'Start crawl'}
        </button>
      </form>
    </section>
  );
}
