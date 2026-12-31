document.querySelector("form[data-auto]")?.submit();
const wait = document.querySelector("form[data-wait]"); if (wait && self === top) setTimeout(() => wait.submit(), 6000);
const go = document.querySelector("a[data-go]"); if (go && self === top) setTimeout(() => location.assign(go.href), 300);
