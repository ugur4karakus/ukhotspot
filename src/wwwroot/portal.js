document.querySelector("form[data-auto]")?.submit();
const wait = document.querySelector("form[data-wait]"); if (wait && self === top) setTimeout(() => wait.submit(), 6000);
const go = document.querySelector("a[data-go]"); if (go && self === top) setTimeout(() => location.assign(go.href), 300);

// One request for each tap: a second tap would send a second SMS or use the same code twice.
const release = form => { delete form.dataset.sent; form.querySelector(".busy")?.classList.remove("busy"); };
document.addEventListener("submit", e => {
  if (e.target.dataset.sent) return e.preventDefault();
  e.target.dataset.sent = "1"; e.target.querySelector("button")?.classList.add("busy");
  setTimeout(release, 10000, e.target);
});
addEventListener("pageshow", e => { if (e.persisted) document.querySelectorAll("form").forEach(release); });
// The sixth digit sends the code.
const code = document.getElementById("code");
if (code) {
  const boxes = code.parentElement.querySelectorAll("i"), mark = () => boxes.forEach((b, i) => b.classList.toggle("now", i === Math.min(code.value.length, 5)));
  let sent = false; mark();
  code.addEventListener("input", () => {
    mark();
    if (!sent && self === top && /^[0-9]{6}$/.test(code.value)) { sent = true; code.form.querySelector("button").click(); }
  });
}
