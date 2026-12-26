package net.minecraft.server.network;

import java.lang.reflect.Method;

/** One copy per NeoForge game layer. Only JDK types cross into the JNI host. */
public final class BridgeHost {
    static final int width, depth, spawnX, spawnY, spawnZ;
    static final byte[] registration, dimensions;
    private static final Method terrain, watch, bind, call;
    static {
        try {
            var host=ClassLoader.getSystemClassLoader().loadClass("Host");
            width=host.getField("width").getInt(null);
            depth=host.getField("depth").getInt(null);
            spawnX=host.getField("spawnX").getInt(null);
            spawnY=host.getField("spawnY").getInt(null);
            spawnZ=host.getField("spawnZ").getInt(null);
            registration=(byte[])host.getField("registration").get(null);
            dimensions=(byte[])host.getField("dimensions").get(null);
            terrain=host.getMethod("terrain",int.class,int.class);
            watch=host.getMethod("watch",int.class);
            bind=host.getMethod("bindNeo",Class.class);
            call=host.getMethod("call",int.class,byte[].class);
        } catch (ReflectiveOperationException e) { throw new ExceptionInInitializerError(e); }
    }
    private static Object invoke(Method method,Object... args) {
        try { return method.invoke(null,args); }
        catch (ReflectiveOperationException e) { throw new IllegalStateException(method.getName(),e); }
    }
    public static void bind() { invoke(bind,Session.class); }
    static byte[] terrain(int x,int z) { return (byte[])invoke(terrain,x,z); }
    static void watch(int key) { invoke(watch,key); }
    static int call(int op,byte[] data) { return (int)invoke(call,op,data); }
}
