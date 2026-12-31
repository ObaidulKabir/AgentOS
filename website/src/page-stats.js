(() => {
  const { endpoint, page } = document.currentScript.dataset;
  const referrer = document.referrer ? new URL(document.referrer) : null;
  const referringSite = referrer && /^https?:$/.test(referrer.protocol) && referrer.origin !== location.origin
    ? referrer.hostname : "";
  fetch(endpoint, {
    method: "POST",
    body: new URLSearchParams({ page, referrer: referringSite }),
    mode: "cors",
    credentials: "omit",
    referrerPolicy: "no-referrer",
    redirect: "error",
    keepalive: true,
  }).catch(() => {});
})();
