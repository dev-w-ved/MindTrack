const params = new URLSearchParams(window.location.search);
const domain = params.get("domain");
if (domain) {
  document.getElementById("heading").textContent = `${domain} is blocked`;
}
