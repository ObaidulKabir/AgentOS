// The few GitHub REST calls the CLA check makes, with the workflow's own token. No dependencies:
// Node's built-in fetch. Tests replace this whole object with an in-memory one.

export function createGitHub({ token, repository, apiUrl = "https://api.github.com", fetchImpl = fetch }) {
  if (!token) throw new Error("GITHUB_TOKEN is not set.");
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository ?? "")) throw new Error("GITHUB_REPOSITORY is not owner/name.");
  const base = `/repos/${repository}`;

  async function call(method, path, body, { allow404 = false } = {}) {
    const response = await fetchImpl(`${apiUrl}${path}`, {
      method,
      headers: {
        Accept: "application/vnd.github+json",
        Authorization: `Bearer ${token}`,
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "agent4world-cla-check",
        ...(body ? { "Content-Type": "application/json" } : {}),
      },
      body: body ? JSON.stringify(body) : undefined,
    });
    if (allow404 && response.status === 404) return null;
    if (!response.ok) {
      const text = await response.text();
      const error = new Error(`GitHub answered ${response.status} to ${method} ${path}: ${text.slice(0, 300)}`);
      error.status = response.status;
      throw error;
    }
    return response.status === 204 ? null : response.json();
  }

  async function all(path) {
    const items = [];
    for (let page = 1; ; page++) {
      const batch = await call("GET", `${path}${path.includes("?") ? "&" : "?"}per_page=100&page=${page}`);
      items.push(...batch);
      if (batch.length < 100) return items;
    }
  }

  const filePath = (path) => path.split("/").map(encodeURIComponent).join("/");
  const branchPath = (branch) => {
    if (!/^[\w.-]+$/.test(branch)) throw new Error(`Unexpected signature branch name: ${branch}`);
    return branch;
  };

  return {
    getPull: (number) => call("GET", `${base}/pulls/${number}`),
    listPullCommits: (number) => all(`${base}/pulls/${number}/commits`),
    listIssueComments: (number) => all(`${base}/issues/${number}/comments`),
    createComment: (number, body) => call("POST", `${base}/issues/${number}/comments`, { body }),
    updateComment: (id, body) => call("PATCH", `${base}/issues/comments/${id}`, { body }),
    createStatus: (sha, status) => call("POST", `${base}/statuses/${sha}`, status),

    /** The store's text and blob sha on the signature branch, or null when the branch or file is missing. */
    async readStore(branch, path) {
      const file = await call("GET", `${base}/contents/${filePath(path)}?ref=${branchPath(branch)}`, undefined, {
        allow404: true,
      });
      if (!file) return null;
      return { text: Buffer.from(file.content, "base64").toString("utf8"), sha: file.sha };
    },

    /**
     * Writes the store. With the sha it read, a change made in between is refused (409), so the caller
     * reads again and retries. With no store yet, the branch is started as an orphan branch that holds
     * only the store, so it never carries a copy of the code.
     */
    async writeStore(branch, path, text, sha, message) {
      const content = Buffer.from(text, "utf8").toString("base64");
      const put = (extra) =>
        call("PUT", `${base}/contents/${filePath(path)}`, { message, content, branch: branchPath(branch), ...extra });
      if (sha) return put({ sha });
      const ref = await call("GET", `${base}/git/ref/heads/${branchPath(branch)}`, undefined, { allow404: true });
      if (ref) return put({});
      const tree = await call("POST", `${base}/git/trees`, {
        tree: [{ path, mode: "100644", type: "blob", content: text }],
      });
      const commit = await call("POST", `${base}/git/commits`, { message, tree: tree.sha, parents: [] });
      return call("POST", `${base}/git/refs`, { ref: `refs/heads/${branchPath(branch)}`, sha: commit.sha });
    },
  };
}
