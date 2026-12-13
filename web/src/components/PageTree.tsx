import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api, errorMessage } from '../api';
import type { TreeNode } from '../types';
import { StatusBadge } from './StatusBadge';

export function PageTree({ jobId, root }: { jobId: string; root: TreeNode }) {
  return (
    <ul className="tree">
      <PageNode jobId={jobId} node={root} />
    </ul>
  );
}

function PageNode({ jobId, node }: { jobId: string; node: TreeNode }) {
  // Depth 0-1 start expanded; state is kept across tree refetches because nodes are keyed by pageId.
  const [expanded, setExpanded] = useState(node.depth <= 1);
  const [showLinks, setShowLinks] = useState(false);
  const hasChildren = node.children.length > 0;

  return (
    <li>
      <div className="node">
        {hasChildren ? (
          <button
            type="button"
            className="toggle"
            aria-expanded={expanded}
            aria-label={expanded ? 'Collapse' : 'Expand'}
            onClick={() => setExpanded((v) => !v)}
          >
            {expanded ? '▾' : '▸'}
          </button>
        ) : (
          <span className="toggle toggle-empty" />
        )}
        <a className="node-url" href={node.url} target="_blank" rel="noopener noreferrer">
          {node.url}
        </a>
        <StatusBadge status={node.status} />
        {node.status === 'Crawled' && (
          <span className="ratio" title="Domain Link Ratio: internal links / total links">
            {(node.domainLinkRatio * 100).toFixed(1)}% ({node.internalLinks}/{node.totalLinks})
          </span>
        )}
        {node.error ? (
          <span className="node-error">{node.error}</span>
        ) : (
          node.httpStatus !== null && node.httpStatus >= 400 && <span className="node-error">HTTP {node.httpStatus}</span>
        )}
        {node.totalLinks > 0 && (
          <button type="button" className="link-button" onClick={() => setShowLinks((v) => !v)}>
            {showLinks ? 'hide links' : 'links'}
          </button>
        )}
        {hasChildren && !expanded && <span className="muted">({node.children.length} hidden)</span>}
      </div>

      {showLinks && <PageLinksList jobId={jobId} pageId={node.pageId} />}

      {hasChildren && expanded && (
        <ul>
          {node.children.map((child) => (
            <PageNode key={child.pageId} jobId={jobId} node={child} />
          ))}
        </ul>
      )}
    </li>
  );
}

function PageLinksList({ jobId, pageId }: { jobId: string; pageId: string }) {
  // Mounted only when the toggle is open, so the request is lazy.
  const { data, isPending, error } = useQuery({
    queryKey: ['links', jobId, pageId],
    queryFn: () => api.getPageLinks(jobId, pageId),
  });

  if (isPending) return <div className="links muted">Loading links...</div>;
  if (error) return <div className="links error">Could not load links: {errorMessage(error)}</div>;
  if (data.links.length === 0) return <div className="links muted">No outgoing links.</div>;

  return (
    <ul className="links">
      <li className="muted">
        Outgoing links found on this page. Internal links are crawled and appear as child pages below; external
        links count toward the ratio but are not followed.
      </li>
      {data.links.map((link, i) => (
        <li key={`${i}-${link.url}`}>
          <span className={`tag ${link.isInternal ? 'tag-internal' : 'tag-external'}`}>
            {link.isInternal ? 'internal' : 'external'}
          </span>
          <a href={link.url} target="_blank" rel="noopener noreferrer">
            {link.url}
          </a>
        </li>
      ))}
    </ul>
  );
}
