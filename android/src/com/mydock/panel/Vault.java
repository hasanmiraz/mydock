// Seals the keys this phone holds (one per computer, for Wi-Fi and for the cable) before they are written down.
// The sealing key is made in the Android Keystore and never leaves it: a copy of the app's files is no use on its own,
// and no use on another phone. What a key is for is sealed in with it, so one cannot be passed off as another.

package com.mydock.panel;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;

import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.Arrays;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class Vault {
    private static final String ALIAS = "mydock-keys", STORE = "AndroidKeyStore", AES = "AES/GCM/NoPadding";
    private static final int IV = 12, TAG = 128;

    private Vault() { }

    private static synchronized SecretKey key(boolean make) throws Exception {
        KeyStore ks = KeyStore.getInstance(STORE);
        ks.load(null);
        SecretKey k = (SecretKey) ks.getKey(ALIAS, null);
        if (k != null || !make) return k;
        KeyGenerator g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, STORE);
        g.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build());
        return g.generateKey();
    }

    /** The sealed text, or null when it could not be sealed (then it must not be written down at all). */
    static String seal(String plain, String about) {
        try {
            Cipher c = Cipher.getInstance(AES);
            c.init(Cipher.ENCRYPT_MODE, key(true)); // the Keystore picks a new random IV each time
            c.updateAAD(about.getBytes(StandardCharsets.UTF_8));
            byte[] iv = c.getIV(), ct = c.doFinal(plain.getBytes(StandardCharsets.UTF_8));
            if (iv.length != IV) return null;
            byte[] out = Arrays.copyOf(iv, IV + ct.length);
            System.arraycopy(ct, 0, out, IV, ct.length);
            return Base64.encodeToString(out, Base64.NO_WRAP);
        } catch (Exception e) {
            Log.w("MyDock", "a key could not be sealed: " + e.getClass().getSimpleName());
            return null;
        }
    }

    /** What was sealed, or "" when it cannot be opened (changed, moved from another phone, or the Keystore was reset). */
    static String open(String sealed, String about) {
        if (sealed == null || sealed.isEmpty()) return "";
        try {
            byte[] b = Base64.decode(sealed, Base64.NO_WRAP);
            SecretKey k = key(false);
            if (k == null || b.length <= IV) return "";
            Cipher c = Cipher.getInstance(AES);
            c.init(Cipher.DECRYPT_MODE, k, new GCMParameterSpec(TAG, b, 0, IV));
            c.updateAAD(about.getBytes(StandardCharsets.UTF_8));
            return new String(c.doFinal(b, IV, b.length - IV), StandardCharsets.UTF_8);
        } catch (Exception e) {
            Log.w("MyDock", "a key could not be opened: " + e.getClass().getSimpleName());
            return "";
        }
    }
}
