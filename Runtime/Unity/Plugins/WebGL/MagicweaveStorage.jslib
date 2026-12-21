// MagicweaveStorage.jslib: the browser's localStorage behind BrowserTokenStore. Apache-2.0.
// MwStoreGet(key), MwStoreSet(key, value), MwStoreRemove(key), MwStoreFree(ptr).
// Nothing here throws into C#: localStorage can be undefined, its getter throws in a third-party iframe and with cookies blocked, and
// its methods throw on quota and in some private modes. Every function catches and answers text, which C# turns into a TokenStoreException
// that the session reports. Answers are malloc'd UTF-8 strings that C# copies and frees with MwStoreFree:
//   MwStoreGet:    "v" + value | "n" (nothing stored) | "e" + message
//   MwStoreSet / MwStoreRemove: 0 on success | the message
// The message is the error's name and text, never the value or the key's contents.
var MagicweaveStorageLibrary = {
  $mwStore: {
    storage: function () {
      var s = window.localStorage; // the getter itself can throw (SecurityError)
      if (s === undefined || s === null) throw new Error('localStorage is not available');
      return s;
    },
    describe: function (e) {
      var name = e && e.name ? e.name : 'Error';
      var text = e && e.message ? e.message : '';
      return name + (text ? ': ' + text : '');
    },
    alloc: function (str) {
      var len = lengthBytesUTF8(str);
      var ptr = _malloc(len + 1);
      stringToUTF8(str, ptr, len + 1);
      return ptr;
    }
  },

  MwStoreGet__deps: ['$mwStore'],
  MwStoreGet: function (keyPtr) {
    try {
      var v = mwStore.storage().getItem(UTF8ToString(keyPtr));
      return mwStore.alloc(v === null || v === undefined ? 'n' : 'v' + v);
    } catch (e) {
      return mwStore.alloc('e' + mwStore.describe(e));
    }
  },

  MwStoreSet__deps: ['$mwStore'],
  MwStoreSet: function (keyPtr, valuePtr) {
    try {
      var s = mwStore.storage();
      var key = UTF8ToString(keyPtr);
      var value = UTF8ToString(valuePtr);
      s.setItem(key, value);
      // A storage that accepts a write and does not keep it (some blocked modes) would lose the rotated refresh token silently.
      if (s.getItem(key) !== value) return mwStore.alloc('localStorage did not keep the write');
      return 0;
    } catch (e) {
      return mwStore.alloc(mwStore.describe(e));
    }
  },

  MwStoreRemove__deps: ['$mwStore'],
  MwStoreRemove: function (keyPtr) {
    try {
      var s = mwStore.storage();
      var key = UTF8ToString(keyPtr);
      s.removeItem(key);
      if (s.getItem(key) !== null) return mwStore.alloc('localStorage did not remove the entry');
      return 0;
    } catch (e) {
      return mwStore.alloc(mwStore.describe(e));
    }
  },

  MwStoreFree__deps: ['$mwStore'],
  MwStoreFree: function (ptr) {
    if (ptr) _free(ptr);
  }
};
mergeInto(LibraryManager.library, MagicweaveStorageLibrary);
