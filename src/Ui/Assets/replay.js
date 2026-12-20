"use strict";

const commentLimit = 4000;
const fetchOptions = { cache: "no-store", redirect: "error" };
const comment = document.querySelector("#comment");
const count = document.querySelector("#comment-count");
const status = document.querySelector("#game-status");
const selectedDirectory = document.querySelector("#selected-directory");
const dialogDefault = document.querySelector("#dialog-default");
const dialog = document.querySelector("#directory-dialog");
const directoryForm = document.querySelector("#directory-form");
const customLocation = document.querySelector("#custom-location");
const customDirectory = document.querySelector("#custom-directory");
const replayFields = document.querySelector("#replay-fields");
const saveButton = document.querySelector("#save");
const result = document.querySelector("#save-result");

let defaultDirectory = null;
let chosenDirectory = null;
let saving = false;

function showDirectory() {
  const defaultText = defaultDirectory ?? "正在获取默认位置…";
  selectedDirectory.textContent = chosenDirectory ?? defaultText;
  dialogDefault.textContent = defaultText;
}

async function loadDefaultDirectory() {
  try {
    const response = await fetch("/default-directory", { ...fetchOptions, signal: AbortSignal.timeout(2000) });
    if (!response.ok) throw new Error();
    const path = await response.json();
    if (typeof path !== "string") throw new Error();
    defaultDirectory = path;
    showDirectory();
  } catch {
    dialogDefault.textContent = "暂时无法获取默认位置，正在重试。";
    if (chosenDirectory === null) selectedDirectory.textContent = dialogDefault.textContent;
    setTimeout(loadDefaultDirectory, 1500);
  }
}

async function pollGame() {
  try {
    const response = await fetch("/game-connected", { ...fetchOptions, signal: AbortSignal.timeout(2000) });
    if (!response.ok) throw new Error();
    const connected = await response.json();
    if (typeof connected !== "boolean") throw new Error();
    status.textContent = connected ? "已连接游戏" : "未连接游戏";
    status.dataset.state = connected ? "connected" : "disconnected";
  } catch {
    status.textContent = "暂时无法获取游戏状态，正在重试";
    status.dataset.state = "unavailable";
  } finally {
    setTimeout(pollGame, 1000);
  }
}

function updateCommentCount() {
  count.textContent = `${comment.value.length.toLocaleString("zh-CN")} / 4,000`;
}

function updateDirectoryChoice() {
  const custom = directoryForm.elements.location.value === "custom";
  customLocation.hidden = !custom;
  customDirectory.disabled = !custom;
  customDirectory.required = custom;
}

document.querySelector("#change-directory").addEventListener("click", () => {
  directoryForm.elements.location.value = chosenDirectory === null ? "default" : "custom";
  customDirectory.value = chosenDirectory ?? "";
  updateDirectoryChoice();
  dialog.showModal();
});
directoryForm.addEventListener("change", updateDirectoryChoice);
document.querySelector("#cancel-directory").addEventListener("click", () => dialog.close());
directoryForm.addEventListener("submit", (event) => {
  event.preventDefault();
  chosenDirectory = directoryForm.elements.location.value === "custom" ? customDirectory.value : null;
  showDirectory();
  dialog.close();
});

function showResult(message, error) {
  result.textContent = message;
  result.dataset.error = String(error);
  result.hidden = false;
}

document.querySelector("#replay-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  if (saving) return;
  if (comment.value.length > commentLimit) {
    showResult("回放备注最多可输入 4,000 个字符。", true);
    return;
  }
  const payload = { comment: comment.value === "" ? null : comment.value };
  if (chosenDirectory !== null) payload.directory = chosenDirectory;

  saving = true;
  replayFields.disabled = true;
  saveButton.textContent = "正在保存…";
  result.hidden = true;
  try {
    const response = await fetch("/save", {
      ...fetchOptions,
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
      signal: AbortSignal.timeout(60_000),
    });
    const message = await response.json();
    if (typeof message !== "string") throw new Error();
    if (response.ok) {
      showResult(`已保存到 ${message}`, false);
      comment.value = "";
      updateCommentCount();
      result.scrollIntoView({ block: "nearest", inline: "nearest" });
    } else {
      showResult(message, true);
    }
  } catch {
    showResult("未收到保存结果，请先检查保存位置，再决定是否重试。", true);
  } finally {
    saving = false;
    replayFields.disabled = false;
    saveButton.textContent = "保存最近回放";
  }
});

comment.addEventListener("input", updateCommentCount);
updateCommentCount();
loadDefaultDirectory();
pollGame();
