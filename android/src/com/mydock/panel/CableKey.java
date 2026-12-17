// The cable: MyDock on the computer tells this app, through adb, which certificate it has and the key that proves this app
// to it. Only adb can call this (the manifest asks for a permission that no other app on the phone gets), so no other app
// can learn the key or put its own in.

package com.mydock.panel;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

public class CableKey extends BroadcastReceiver {
    @Override
    public void onReceive(Context c, Intent i) {
        String fp = i.getStringExtra("fp"), key = i.getStringExtra("key");
        if (fp == null || key == null || !fp.matches("[0-9a-f]{64}") || !key.matches("[0-9a-f]{64}")) return;
        boolean kept = c.getSharedPreferences("mydock", Context.MODE_PRIVATE).edit().putString("cableFp", fp).putString("cableKey", key).commit();
        if (kept && isOrderedBroadcast()) setResultCode(1); // the computer looks for this
    }
}
