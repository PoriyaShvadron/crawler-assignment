import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api, errorMessage } from '../api';
import type { PageLink, TreeNode } from '../types';
import { classifyLinks } from './classifyLinks';
import { StatusBadge } from './StatusBadge';

/**
 * Shared state of one tree. Expansion lives here, not in each node, so that jumping to a page can open
 * every ancestor on the way to it.
 */
interface TreeState {
  jobId: string;
  /** Every page of the job by URL, so a link can be matched to the page it points to. */
  pages: ReadonlyMap<string, TreeNode>;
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

/**
 * A URL on one line, cut with an ellipsis when it does not fit. Clicking the text shows it whole (and again
 * cuts it); the arrow opens it in a new tab.
 */
function Url({ url }: { url: string }) {
  const [full, setFull] = useState(false);
  return (
    <span className="url">
      <button
        type="button"
        className={`url-text${full ? ' url-full' : ''}`}
        title={full ? 'Click to shorten' : url}
        aria-expanded={full}
        onClick={() => setFull((v) => !v)}
      >
        {url}
      </button>
      <a className="url-open" href={url} target="_blank" rel="noopener noreferrer" title="Open in a new tab" aria-label="Open in a new tab">
        ↗
      </a>
    </span>
  );
}

/** The page's own line: URL, status, link ratio and error. */
function PageSummary({ node }: { node: TreeNode }) {
  return (
    <>
      <Url url={node.url} />
      <StatusBadge status={node.status} />
      {node.status === 'Crawled' && (
        <span className="ratio" title="Domain Link Ratio: internal links / total links">
          {/* No percentage for a page without links: 0/0 has no ratio. */}
          {node.totalLinks > 0 && `${(node.domainLinkRatio * 100).toFixed(1)}% `}({node.internalLinks}/{node.totalLinks})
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
        {expandable && (
          <button
            type="button"
            className="toggle"
            aria-expanded={expanded}
            aria-label={expanded ? 'Collapse' : 'Expand'}
            onClick={() => toggle(node.pageId)}
          >
            {expanded ? '▾' : '▸'}
          </button>
        )}
        <span className="node-body">
          <PageSummary node={node} />
          {expandable && !expanded && node.totalLinks > 0 && <span className="muted">({node.totalLinks} links)</span>}
        </span>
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
        <span className="node-body">
          <PageSummary node={node} />
          <button
            type="button"
            className="link-button"
            title="This page was first discovered from another page"
            onClick={() => jumpTo(node.pageId)}
          >
            ↪ show in tree
          </button>
        </span>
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

  return (
    <ul>
      {classifyLinks(node, data.links, pages).map((row) => {
        switch (row.kind) {
          case 'child':
            return <PageNode key={row.key} node={row.node} />;
          case 'reference':
            return <PageReference key={row.key} node={row.node} />;
          case 'link':
            return <LinkRowItem key={row.key} link={row.link} self={row.self} />;
        }
      })}
    </ul>
  );
}

/** A link that is not a crawled page (or is the page itself): tag and URL. */
function LinkRowItem({ link, self }: { link: PageLink; self: boolean }) {
  return (
    <li>
      <div className="node link-row">
        <span className="node-body">
          <span className={`tag ${link.isInternal ? 'tag-internal' : 'tag-external'}`}>
            {self ? 'this page' : link.isInternal ? 'internal' : 'external'}
          </span>
          <Url url={link.url} />
        </span>
      </div>
    </li>
  );
}
