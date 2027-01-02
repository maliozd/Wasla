// The product form's option groups (WAS-415): adding and removing groups and options. A new entry is a copy of the page's own
// template with a key of its own; the fields are posted by key (Groups.Index), so nothing is numbered again after a removal.
(function (root, factory) {
  "use strict";

  const api = factory(root);
  if (typeof module === "object" && module.exports) module.exports = api;
  if (root && root.document) {
    root.WaslaProductForm = api;
    // The setup page binds its own parts (setup.js).
    if (!root.document.querySelector("[data-setup]")) api.bind(root.document);
  }
})(typeof window !== "undefined" ? window : globalThis, function (root) {
  "use strict";

  /** The template's markup with real keys. An option goes into a group, so it takes the group's key as well. */
  function fill(html, groupKey, optionKey) {
    return html.replaceAll("__group__", groupKey).replaceAll("__option__", optionKey);
  }

  /** The entry that takes the focus after the one at index was removed: the next, or the last one left. */
  function afterRemoval(entries, index) {
    return entries[Math.min(index, entries.length - 1)] || null;
  }

  function bind(doc) {
    const section = doc.querySelector("[data-option-groups]");
    if (!section) return;
    const groups = section.querySelector("[data-groups]");
    const addGroup = section.querySelector("[data-add-group]");
    const groupHtml = doc.querySelector("[data-group-template]").innerHTML;
    const optionHtml = doc.querySelector("[data-option-template]").innerHTML;

    // The server's keys are numbers, so these never meet one.
    let added = 0;
    const newKey = function () { return "n" + (++added); };

    function add(list, html, nameField) {
      list.insertAdjacentHTML("beforeend", html);
      if (root.WaslaChoiceRule) root.WaslaChoiceRule.show(list.lastElementChild);
      list.lastElementChild.querySelector(nameField).focus();
    }

    function remove(entry, selector, nameField, fallback) {
      const list = entry.parentElement;
      const index = Array.prototype.indexOf.call(list.querySelectorAll(selector), entry);
      entry.remove();
      const next = afterRemoval(list.querySelectorAll(selector), index);
      (next ? next.querySelector(nameField) : fallback).focus();
    }

    section.addEventListener("click", function (event) {
      const button = event.target.closest("button");
      if (!button) return;
      const group = button.closest("[data-group]");
      if (button === addGroup) {
        add(groups, fill(groupHtml, newKey(), ""), "[data-group-name]");
      } else if (button.matches("[data-add-option]")) {
        add(group.querySelector("[data-options]"), fill(optionHtml, group.getAttribute("data-group"), newKey()), "[data-option-name]");
      } else if (button.matches("[data-remove-option]")) {
        remove(button.closest("[data-option]"), "[data-option]", "[data-option-name]", group.querySelector("[data-add-option]"));
      } else if (button.matches("[data-remove-group]")) {
        remove(group, "[data-group]", "[data-group-name]", addGroup);
      }
    });
  }

  return { fill: fill, afterRemoval: afterRemoval, bind: bind };
});
