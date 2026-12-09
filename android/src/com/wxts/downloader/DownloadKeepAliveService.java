package com.wxts.downloader;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.os.Build;
import android.os.IBinder;

/**
 * 前台服务：让下载在切到后台 / 息屏时继续跑。
 *
 * 这个 App 的下载线程还在 Activity 里，没有搬进 Service（改造成本太高）；
 * 但 Android 只要进程不在"前台服务"里，切后台一阵子就会把进程回收，
 * 线程自然就没了。所以这里起一个常驻前台通知，把进程的优先级抬起来，
 * 下载线程就能继续跑。下载结束/取消时把它关掉。
 */
public class DownloadKeepAliveService extends Service {

    public static final String CHANNEL_ID = "wxts_download";
    public static final int NOTIFY_ID = 20261209;
    public static final String ACTION_START = "com.wxts.downloader.KEEPALIVE_START";
    public static final String ACTION_UPDATE = "com.wxts.downloader.KEEPALIVE_UPDATE";
    public static final String ACTION_STOP = "com.wxts.downloader.KEEPALIVE_STOP";
    public static final String EXTRA_TEXT = "text";

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent == null ? ACTION_START : intent.getAction();
        if (ACTION_STOP.equals(action)) {
            try {
                stopForeground(true);
            } catch (Throwable ignored) {
            }
            stopSelf();
            return START_NOT_STICKY;
        }
        String text = "正在下载…";
        if (intent != null && intent.hasExtra(EXTRA_TEXT)) {
            String t = intent.getStringExtra(EXTRA_TEXT);
            if (t != null && t.length() > 0) {
                text = t;
            }
        }
        Notification n = build(this, text, -1);
        try {
            if (Build.VERSION.SDK_INT >= 29) {
                startForeground(NOTIFY_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
            } else {
                startForeground(NOTIFY_ID, n);
            }
        } catch (Throwable t) {
            // 有些系统（或没给通知权限时）会抛，这时至少别崩
            try {
                startForeground(NOTIFY_ID, n);
            } catch (Throwable ignored) {
            }
        }
        return START_NOT_STICKY;
    }

    /* ---------------- 给 Activity 用的三个静态方法 ---------------- */

    public static void start(Context ctx, String text) {
        try {
            Intent i = new Intent(ctx, DownloadKeepAliveService.class);
            i.setAction(ACTION_START);
            i.putExtra(EXTRA_TEXT, text);
            if (Build.VERSION.SDK_INT >= 26) {
                ctx.startForegroundService(i);
            } else {
                ctx.startService(i);
            }
        } catch (Throwable ignored) {
        }
    }

    public static void update(Context ctx, String text, int progressMilli) {
        try {
            NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm == null) {
                return;
            }
            nm.notify(NOTIFY_ID, build(ctx, text, progressMilli));
        } catch (Throwable ignored) {
        }
    }

    public static void stop(Context ctx) {
        try {
            Intent i = new Intent(ctx, DownloadKeepAliveService.class);
            i.setAction(ACTION_STOP);
            ctx.startService(i);
        } catch (Throwable ignored) {
        }
        try {
            ctx.stopService(new Intent(ctx, DownloadKeepAliveService.class));
            NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm != null) {
                nm.cancel(NOTIFY_ID);
            }
        } catch (Throwable ignored) {
        }
    }

    private static Notification build(Context ctx, String text, int progressMilli) {
        Notification.Builder b;
        if (Build.VERSION.SDK_INT >= 26) {
            NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm != null) {
                NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "下载进度",
                        NotificationManager.IMPORTANCE_LOW);
                ch.setShowBadge(false);
                ch.setSound(null, null);
                nm.createNotificationChannel(ch);
            }
            b = new Notification.Builder(ctx, CHANNEL_ID);
        } else {
            b = new Notification.Builder(ctx);
        }
        b.setContentTitle("妄想天使下载器")
                .setContentText(text)
                .setSmallIcon(android.R.drawable.stat_sys_download)
                .setOngoing(true)
                .setOnlyAlertOnce(true);
        // 进度条：progressMilli<0 表示还在探测大小（转圈）；已知就打实际进度（0~1000，和界面上那条一致）
        if (progressMilli >= 0) {
            b.setProgress(1000, Math.max(0, Math.min(1000, progressMilli)), false);
        } else {
            b.setProgress(0, 0, true);
        }
        // 点通知回 App（targetSdk 34：PendingIntent 必须显式 IMMUTABLE/MUTABLE）
        try {
            Intent tap = new Intent(ctx, MainActivity.class);
            tap.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP);
            b.setContentIntent(PendingIntent.getActivity(ctx, 0, tap,
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
        } catch (Throwable ignored) {
        }
        return b.build();
    }
}
