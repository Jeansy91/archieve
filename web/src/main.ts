import "@fontsource-variable/archivo/wdth.css";
import { createApp } from "vue";
import App from "./App.vue";
import { inClient } from "./lib/client";
import { router } from "./router";
import "./style.css";

// The menu of the webview offers reloading and the like, which is not for an app.
if (inClient) window.addEventListener("contextmenu", (event) => event.preventDefault());

createApp(App).use(router).mount("#app");
