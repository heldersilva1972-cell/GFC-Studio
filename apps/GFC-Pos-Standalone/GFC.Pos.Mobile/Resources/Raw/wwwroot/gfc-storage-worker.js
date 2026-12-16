// GFC POS Terminal - Background Persistence Worker
// Handles all JSON serialization and IndexedDB writes off the Main UI Thread.

const DB_NAME = "GfcPosDB";
const STORE_NAME = "PersistenceStore";
const DB_VERSION = 1;

let db = null;

// Initialize DB
const initDB = () => {
    return new Promise((resolve, reject) => {
        const request = indexedDB.open(DB_NAME, DB_VERSION);
        request.onupgradeneeded = (e) => {
            const db = e.target.result;
            if (!db.objectStoreNames.contains(STORE_NAME)) {
                db.createObjectStore(STORE_NAME);
            }
        };
        request.onsuccess = (e) => {
            db = e.target.result;
            resolve(db);
        };
        request.onerror = (e) => reject(e.target.error);
    });
};

self.onmessage = async (e) => {
    if (!db) await initDB();
    
    const { action, key, value } = e.data;
    
    switch (action) {
        case "set": {
            const tx = db.transaction(STORE_NAME, "readwrite");
            const store = tx.objectStore(STORE_NAME);
            const json = typeof value === "string" ? value : JSON.stringify(value);
            const request = store.put(json, key);
            request.onsuccess = () => {
                self.postMessage({ action: "set_result", key, status: "success" });
            };
            break;
        }
            
        case "get": {
            const tx = db.transaction(STORE_NAME, "readonly");
            const store = tx.objectStore(STORE_NAME);
            const request = store.get(key);
            request.onsuccess = () => {
                self.postMessage({ action: "get_result", key, value: request.result });
            };
            request.onerror = () => {
                self.postMessage({ action: "get_result", key, value: null, error: "IndexedDB Read Failed" });
            };
            break;
        }
            
        case "remove": {
            const tx = db.transaction(STORE_NAME, "readwrite");
            const store = tx.objectStore(STORE_NAME);
            store.delete(key);
            break;
        }
            
        case "getAll": {
            const tx = db.transaction(STORE_NAME, "readonly");
            const store = tx.objectStore(STORE_NAME);
            const all = [];
            const request = store.openCursor();
            request.onsuccess = (e) => {
                const cursor = e.target.result;
                if (cursor) {
                    try {
                        let parsedData = cursor.value;
                        if (typeof cursor.value === "string") {
                            try {
                                parsedData = JSON.parse(cursor.value);
                            } catch {
                                parsedData = cursor.value;
                            }
                        }
                        all.push({ key: cursor.key, data: parsedData });
                    } catch (itemErr) {
                        console.warn("[GFC POS WORKER] Failed to parse item", cursor.key, itemErr);
                    }
                    cursor.continue();
                } else {
                    self.postMessage({ action: "getAll_result", value: all });
                }
            };
            request.onerror = (e) => {
                console.error("[GFC POS WORKER] getAll cursor error:", e.target.error);
                self.postMessage({ action: "getAll_result", value: all });
            };
            break;
        }

        case "getByPrefix": {
            const tx = db.transaction(STORE_NAME, "readonly");
            const store = tx.objectStore(STORE_NAME);
            const items = [];
            const range = typeof key === "string" && key.length > 0
                ? IDBKeyRange.bound(key, key + "\uffff")
                : null;
            const request = store.openCursor(range);
            request.onsuccess = (e) => {
                const cursor = e.target.result;
                if (cursor) {
                    try {
                        let parsedData = cursor.value;
                        if (typeof cursor.value === "string") {
                            try {
                                parsedData = JSON.parse(cursor.value);
                            } catch {
                                parsedData = cursor.value;
                            }
                        }
                        items.push({ key: cursor.key, data: parsedData });
                    } catch (itemErr) {
                        console.warn("[GFC POS WORKER] Failed to parse item", cursor.key, itemErr);
                    }
                    cursor.continue();
                } else {
                    self.postMessage({ action: "getByPrefix_result", key, value: items });
                }
            };
            request.onerror = (e) => {
                console.error("[GFC POS WORKER] getByPrefix cursor error:", e.target.error);
                self.postMessage({ action: "getByPrefix_result", key, value: items });
            };
            break;
        }

        case "getKeysByPrefix": {
            const tx = db.transaction(STORE_NAME, "readonly");
            const store = tx.objectStore(STORE_NAME);
            const keys = [];
            const range = typeof key === "string" && key.length > 0
                ? IDBKeyRange.bound(key, key + "\uffff")
                : null;
            const request = store.openKeyCursor(range);
            request.onsuccess = (e) => {
                const cursor = e.target.result;
                if (cursor) {
                    keys.push(cursor.key);
                    cursor.continue();
                } else {
                    self.postMessage({ action: "getKeysByPrefix_result", key, value: keys });
                }
            };
            request.onerror = (e) => {
                console.error("[GFC POS WORKER] getKeysByPrefix cursor error:", e.target.error);
                self.postMessage({ action: "getKeysByPrefix_result", key, value: keys });
            };
            break;
        }

        case "clearPrefix": {
            const tx = db.transaction(STORE_NAME, "readwrite");
            const store = tx.objectStore(STORE_NAME);
            const request = store.openCursor();
            let count = 0;
            request.onsuccess = (e) => {
                const cursor = e.target.result;
                if (cursor) {
                    if (typeof cursor.key === 'string' && cursor.key.startsWith(key)) {
                        store.delete(cursor.key);
                        count++;
                    }
                    cursor.continue();
                } else {
                    self.postMessage({ action: "clearPrefix_result", key, status: "success", count });
                }
            };
            request.onerror = (e) => {
                self.postMessage({ action: "clearPrefix_result", key, status: "error", error: e.target.error, count: 0 });
            };
            break;
        }
    }
};

console.log("[GFC POS WORKER] Persistence Service Initialized");
