import { useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api, errorMessage } from '../api';
import type { TreeNode } from '../types';
import { StatusBadge } from './StatusBadge';

/** Every page of the job by URL, so a link can be matched to the page it points to. */
type PageIndex = Map<string, TreeNode>;

export function PageTree({ jobId, root }: { jobId: string; root: TreeNode }) {
  const pages = useMemo(() => {
    const index: PageIndex = new Map();
    const visit = (node: TreeNode) => {
      index.set(node.url, node);
      node.children.forEach(visit);
    };
    visit(root);
    return index;
  }, [root]);

  return (
    <ul className="tree">
      <PageNode jobId={jobId} node={root} pages={pages} defaultExpanded />
    </ul>
  );
}

interface PageNodeProps {
  jobId: string;
  node: TreeNode;
  pages: PageIndex;
  defaultExpanded?: boolean;
  /** Set when this page is shown under a page other than the one that first discovered it. */
  reference?: boolean;
}

function PageNode({ jobId, node, pages, defaultExpanded = false, reference = false }: PageNodeProps) {
  // State is kept across tree refetches because nodes are keyed by pageId.
  const [expanded, setExpanded] = useState(defaultExpanded);
  const expandable = node.totalLinks > 0 || node.children.length > 0;

  return (
    <li>
      <div className="node">
        {expandable ? (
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
        {reference && (
          <span className="muted" title="This page was first discovered from another page">
            (also linked elsewhere)
          </span>
        )}
        {expandable && !expanded && node.totalLinks > 0 && <span className="muted">({node.totalLinks} links)</span>}
      </div>

      {expanded && <PageLinks jobId={jobId} node={node} pages={pages} />}
    </li>
  );
}

/**
 * The page's outgoing links, in one list. A link to a page in the tree is shown as that page, with its own
 * expand toggle; any other link (external, or internal but not crawled) is a plain row.
 */
function PageLinks({ jobId, node, pages }: { jobId: string; node: TreeNode; pages: PageIndex }) {
  // Mounted only when the node is expanded, so the request is lazy.
  const { data, isPending, error } = useQuery({
    queryKey: ['links', jobId, node.pageId],
    queryFn: () => api.getPageLinks(jobId, node.pageId),
    enabled: node.totalLinks > 0,
  });

  const childIds = new Set(node.children.map((c) => c.pageId));
  const childNodes = node.children.map((child) => (
    <PageNode key={child.pageId} jobId={jobId} node={child} pages={pages} />
  ));

  if (node.totalLinks > 0 && isPending) return <div className="links muted">Loading links...</div>;
  if (error || !data) {
    return (
      <>
        {error && <div className="links error">Could not load links: {errorMessage(error)}</div>}
        {childNodes.length > 0 && <ul>{childNodes}</ul>}
      </>
    );
  }

  // Children not found among the links (should not happen) are still shown, so no page drops out of the tree.
  const linkedUrls = new Set(data.links.map((l) => l.url));
  const unlinkedChildren = node.children.filter((c) => !linkedUrls.has(c.url));

  return (
    <ul>
      {data.links.map((link, i) => {
        const page = pages.get(link.url);
        if (page && page.pageId !== node.pageId) {
          return (
            <PageNode
              key={`${i}-${page.pageId}`}
              jobId={jobId}
              node={page}
              pages={pages}
              reference={!childIds.has(page.pageId)}
            />
          );
        }
        return (
          <li key={`${i}-${link.url}`}>
            <div className="node link-row">
              <span className="toggle toggle-empty" />
              <span className={`tag ${link.isInternal ? 'tag-internal' : 'tag-external'}`}>
                {link.isInternal ? 'internal' : 'external'}
              </span>
              <a className="node-url" href={link.url} target="_blank" rel="noopener noreferrer">
                {link.url}
              </a>
            </div>
          </li>
        );
      })}
      {unlinkedChildren.map((child) => (
        <PageNode key={child.pageId} jobId={jobId} node={child} pages={pages} />
      ))}
    </ul>
  );
}
