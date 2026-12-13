import type { PageLink, TreeNode } from '../types';

/** One row in a page's list of outgoing links. */
export type LinkRow =
  /** A page this page discovered: shown in full, with its own expand toggle. */
  | { kind: 'child'; key: string; node: TreeNode }
  /** A crawled page discovered from another page: shown, but expandable only where it was discovered. */
  | { kind: 'reference'; key: string; node: TreeNode }
  /** Any other link (external, internal but not crawled, or the page itself). */
  | { kind: 'link'; key: string; link: PageLink; self: boolean };

/**
 * Decides how each of a page's links is shown. A child is placed once, so every page has exactly one place in
 * the tree; a repeat of its link becomes a reference. Children missing from the links (should not happen) are
 * appended, so no page drops out of the tree.
 *
 * @param pages every page of the job by URL
 */
export function classifyLinks(node: TreeNode, links: PageLink[], pages: ReadonlyMap<string, TreeNode>): LinkRow[] {
  const childIds = new Set(node.children.map((c) => c.pageId));
  const placed = new Set<string>();

  const rows = links.map((link, i): LinkRow => {
    const page = pages.get(link.url);
    if (page && page.pageId !== node.pageId) {
      const key = `${i}-${page.pageId}`;
      if (childIds.has(page.pageId) && !placed.has(page.pageId)) {
        placed.add(page.pageId);
        return { kind: 'child', key, node: page };
      }
      return { kind: 'reference', key, node: page };
    }
    return { kind: 'link', key: `${i}-${link.url}`, link, self: link.url === node.url };
  });

  const linkedUrls = new Set(links.map((l) => l.url));
  for (const child of node.children) {
    if (!linkedUrls.has(child.url)) rows.push({ kind: 'child', key: child.pageId, node: child });
  }
  return rows;
}
