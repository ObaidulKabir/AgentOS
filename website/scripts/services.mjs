import { escapeHtml } from "./html.mjs";

export function serviceOrigin(config) {
  if (config.websiteServiceOrigin == null) return null;
  const site = new URL(config.domain);
  const service = new URL(config.websiteServiceOrigin);
  if (service.protocol !== "https:" || service.origin !== config.websiteServiceOrigin
    || service.port || !service.hostname.endsWith(`.${site.hostname}`)) {
    throw new Error("websiteServiceOrigin must be an HTTPS origin on a subdomain of the site.");
  }
  return service.origin;
}

export const statsScript = "/page-stats.js";

export function statsTag(origin, route) {
  return `<script defer src="${statsScript}" data-endpoint="${origin}/page-view" data-page="${escapeHtml(route)}"></script>`;
}
