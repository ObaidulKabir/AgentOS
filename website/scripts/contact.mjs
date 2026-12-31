import { escapeHtml } from "./html.mjs";
import { serviceOrigin } from "./services.mjs";

export function retentionDays(value) {
  if (value === null || (Number.isSafeInteger(value) && value > 0 && value <= 36500)) return value;
  throw new Error("leadRetentionDays must be null (undecided) or a positive whole number of days (up to 36500).");
}

export function privacyContact(address) {
  if (address === "[owner's decision]") return "The privacy contact address has not been set.";
  if (typeof address !== "string" || !/^[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}$/i.test(address)) {
    throw new Error("contactAddress must be an email address or the [owner's decision] placeholder.");
  }
  const [local, domain] = address.split("@");
  return `Email <a href="mailto:${encodeURIComponent(local)}@${domain}">${escapeHtml(address)}</a>.`;
}

export function securityReporting(repositoryUrl) {
  return `<a href="${escapeHtml(repositoryUrl)}/blob/master/SECURITY.md">SECURITY.md</a> and
    <a href="${escapeHtml(repositoryUrl)}/security/advisories/new">GitHub private vulnerability reporting</a>`;
}

export function contactDetails(config) {
  const days = retentionDays(config.leadRetentionDays);
  const service = serviceOrigin(config);
  const contact = privacyContact(config.contactAddress);
  if (service && config.contactAddress === "[owner's decision]") {
    throw new Error("Set contactAddress before enabling the website service.");
  }
  return `
    <table>
      <thead>
        <tr><th scope="col">Question</th><th scope="col">Where it goes</th><th scope="col">Target first answer</th></tr>
      </thead>
      <tbody>
        <tr><td>How do I…? General usage</td><td><a href="${escapeHtml(config.discussionsUrl)}">GitHub Discussions</a></td><td>2 business days</td></tr>
        <tr><td>Bug report or feature request</td><td><a href="${escapeHtml(config.issuesUrl)}">GitHub Issues</a></td><td>2 business days</td></tr>
        <tr><td>Pilot, pricing, or partnership</td><td><a href="#talk-to-us">Talk to us</a></td><td>1 business day${service ? "" : " once the form is open"}</td></tr>
        <tr><td>Security vulnerability</td><td>${securityReporting(config.repositoryUrl)} — never post publicly</td><td>Acknowledged in 2 business days</td></tr>
        <tr><td>Privacy or data request</td><td><a href="#privacy">Contact address in the privacy notice</a></td><td>As the law requires</td></tr>
      </tbody>
    </table>

    <h2 id="talk-to-us">Talk to us</h2>
    ${service ? `
    <p id="contact-use">We send your name, email and message to our shared inbox so we can respond. See the <a href="#privacy">privacy notice</a>.</p>
    <form method="post" action="${service}/contact" aria-describedby="contact-use">
      <p><label>Name <input name="name" autocomplete="name" maxlength="120" required></label></p>
      <p><label>Email <input name="email" type="email" autocomplete="email" maxlength="254" required></label></p>
      <p><label>Message <textarea name="message" rows="8" maxlength="4000" required></textarea></label></p>
      <button class="btn btn-primary" type="submit">Send message</button>
    </form>` : "<p>The sales and pilot form is not open yet.</p>"}

    <h2 id="privacy">Privacy notice for sales and pilot requests</h2>
    ${service ? `<p>The form relay sends your request to our shared inbox and does not keep a copy. We count page views by page
      and referring site without cookies, visitor identifiers, or advertising trackers.</p>` : `<p>When the form opens, we will use your name, email and message to respond to and track your request. The tracker keeps those
      details with the request state and receipt date. This site sets no cookies and loads no third-party trackers.</p>
    <p>${days === null ? "The retention period is not yet set." : `Tracker records are deleted after ${days} ${days === 1 ? "day" : "days"}.`}</p>`}
    <p>${contact}</p>`;
}
