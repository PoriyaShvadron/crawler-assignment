import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api, errorMessage } from '../api';
import type { TreeNode } from '../types';
import { StatusBadge } from './StatusBadge';

/**
 * Shared state of one tree. Expansion lives here, not in each node, so that jumping to a page can open
 * every ancestor on the way to it.
 */
interface TreeState {
  jobId: string;
  /** Every page of the job by URL, so a link can be matched to the page it points to. */
  pages: Map<string, TreeNode>;
  isExpanded: (pageId: string) => boolean;
  toggle: (pageId: string) => void;
  /** Opens the page's ancestors, scrolls to the page where it was discovered and highlights it. */
  jumpTo: (pageId: string) => void;
  highlighted: string | null;
}

const TreeContext = createContext<TreeState | null>(null);

function useTree(): TreeState {
  const tree = useContext(TreeContext);
  if (!tree) throw new Error('useTree must be used inside PageTree');
  return tree;
}

const HIGHLIGHT_MS = 2000;

export function PageTree({ jobId, root }: { jobId: string; root: TreeNode }) {
  const { pages, parents } = useMemo(() => {
    const pages = new Map<string, TreeNode>();
    const parents = new Map<string, string>();
    const visit = (node: TreeNode) => {
      pages.set(node.url, node);
      for (const child of node.children) {
        parents.set(child.pageId, node.pageId);
        visit(child);
      }
    };
    visit(root);
    return { pages, parents };
  }, [root]);

  // Keyed by pageId, so expansion survives tree refetches.
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set([root.pageId]));
  const [highlighted, setHighlighted] = useState<string | null>(null);
  const highlightTimer = useRef<ReturnType<typeof setTimeout>>();

  useEffect(() => () => clearTimeout(highlightTimer.current), []);

  const toggle = useCallback((pageId: string) => {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (!next.delete(pageId)) next.add(pageId);
      return next;
    });
  }, []);

  const jumpTo = useCallback(
    (pageId: string) => {
      setExpanded((prev) => {
        const next = new Set(prev);
        for (let id = parents.get(pageId); id !== undefined; id = parents.get(id)) next.add(id);
        return next;
      });
      setHighlighted(pageId);
      clearTimeout(highlightTimer.current);
      highlightTimer.current = setTimeout(() => setHighlighted(null), HIGHLIGHT_MS);
    },
    [parents],
  );

  const state = useMemo<TreeState>(
    () => ({ jobId, pages, isExpanded: (id) => expanded.has(id), toggle, jumpTo, highlighted }),
    [jobId, pages, expanded, toggle, jumpTo, highlighted],
  );

  return (
    <TreeContext.Provider value={state}>
      <ul className="tree">
        <PageNode node={root} />
      </ul>
    </TreeContext.Provider>
  );
}

/** The page's own line: URL, status, link ratio and error. */
function PageSummary({ node }: { node: TreeNode }) {
  return (
    <>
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
    </>
  );
}

/**
 * A page at the place it was discovered: the only place it can be expanded, so the tree is never deeper
 * than the crawl.
 */
function PageNode({ node }: { node: TreeNode }) {
  const { isExpanded, toggle, highlighted } = useTree();
  const expanded = isExpanded(node.pageId);
  const expandable = node.totalLinks > 0 || node.children.length > 0;
  const isHighlighted = highlighted === node.pageId;
  const rowRef = useRef<HTMLDivElement>(null);

  // Runs also when the node mounts late (its parent's links were still loading when the jump started).
  useEffect(() => {
    if (isHighlighted) rowRef.current?.scrollIntoView({ behavior: 'smooth', block: 'center' });
  }, [isHighlighted]);

  return (
    <li>
      <div ref={rowRef} className={`node${isHighlighted ? ' node-highlight' : ''}`}>
        {expandable ? (
          <button
            type="button"
            className="toggle"
            aria-expanded={expanded}
            aria-label={expanded ? 'Collapse' : 'Expand'}
            onClick={() => toggle(node.pageId)}
          >
            {expanded ? '▾' : '▸'}
          </button>
        ) : (
          <span className="toggle toggle-empty" />
        )}
        <PageSummary node={node} />
        {expandable && !expanded && node.totalLinks > 0 && <span className="muted">({node.totalLinks} links)</span>}
      </div>

      {expanded && <PageLinks node={node} />}
    </li>
  );
}

/** A link to a page that was discovered from another page: shown, but expanded only where it was discovered. */
function PageReference({ node }: { node: TreeNode }) {
  const { jumpTo } = useTree();
  return (
    <li>
      <div className="node">
        <span className="toggle toggle-empty" />
        <PageSummary node={node} />
        <button
          type="button"
          className="link-button"
          title="This page was first discovered from another page"
          onClick={() => jumpTo(node.pageId)}
        >
          ↪ show in tree
        </button>
      </div>
    </li>
  );
}

/**
 * The page's outgoing links, in one list. A link to a page this page discovered is that page, with its own
 * expand toggle; a link to a page discovered elsewhere is a reference to it; any other link (external, or
 * internal but not crawled) is a plain row.
 */
function PageLinks({ node }: { node: TreeNode }) {
  const { jobId, pages } = useTree();
  // Mounted only when the node is expanded, so the request is lazy.
  const { data, isPending, error } = useQuery({
    queryKey: ['links', jobId, node.pageId],
    queryFn: () => api.getPageLinks(jobId, node.pageId),
    enabled: node.totalLinks > 0,
  });

  const childNodes = node.children.map((child) => <PageNode key={child.pageId} node={child} />);

  if (node.totalLinks > 0 && isPending) return <div className="links muted">Loading links...</div>;
  if (error || !data) {
    return (
      <>
        {error && <div className="links error">Could not load links: {errorMessage(error)}</div>}
        {childNodes.length > 0 && <ul>{childNodes}</ul>}
      </>
    );
  }

  const childIds = new Set(node.children.map((c) => c.pageId));
  // A child is rendered as a full node once, so it has one place in the tree; a repeat of its link is a reference.
  const placed = new Set<string>();
  // Children not found among the links (should not happen) are still shown, so no page drops out of the tree.
  const linkedUrls = new Set(data.links.map((l) => l.url));
  const unlinkedChildren = node.children.filter((c) => !linkedUrls.has(c.url));

  return (
    <ul>
      {data.links.map((link, i) => {
        const page = pages.get(link.url);
        if (page && page.pageId !== node.pageId) {
          if (childIds.has(page.pageId) && !placed.has(page.pageId)) {
            placed.add(page.pageId);
            return <PageNode key={`${i}-${page.pageId}`} node={page} />;
          }
          return <PageReference key={`${i}-${page.pageId}`} node={page} />;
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
        <PageNode key={child.pageId} node={child} />
      ))}
    </ul>
  );
}
