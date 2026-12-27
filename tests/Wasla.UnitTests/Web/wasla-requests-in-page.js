// Shared test helper (not a test file): puts the real wasla-requests.js on a fake page, as the tenant layouts load it
// before every page script. The page's own fake fetch and document are used.
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "..", "..", "..", "src", "Wasla.Web", "wwwroot", "js", "wasla-requests.js"), "utf8");

/** context is the object a test runs a page script with; its window gets WaslaRequests. */
function addRequests(context) {
  const page = {
    document: context.document,
    navigator: context.navigator,
    location: context.window.location,
    fetch: (...args) => context.fetch(...args)
  };
  vm.runInNewContext(source, { window: page, URL, Promise });
  context.window.WaslaRequests = page.WaslaRequests;
  return context;
}

module.exports = { addRequests, source };
