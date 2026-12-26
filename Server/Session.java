package net.minecraft.server.network;


import java.io.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.zip.*;
import net.minecraft.server.MinecraftServer;

public final class Session {
 private static final Path run=Path.of(System.getProperty("user.dir"));
 private static volatile MinecraftServer server;
 private static Path work,world;
 public static String config(String name){return run.resolve(name.equals("server.properties")?"embedded.properties":name).toString();}
 public static void capture(MinecraftServer value){server=value;}
 private static void copy(Path from,Path to)throws IOException{try(var paths=Files.walk(from)){for(Path p:paths.toList()){Path d=to.resolve(from.relativize(p));if(Files.isSymbolicLink(p))throw new IOException("Unexpected link");if(Files.isDirectory(p))Files.createDirectories(d);else if(!p.getFileName().toString().equals("session.lock"))Files.copy(p,d);}}}
 private static void discard(Path dir)throws IOException{try(var paths=Files.walk(dir)){for(Path p:paths.sorted(Comparator.reverseOrder()).toList())Files.delete(p);}}
 private static void open(String source)throws Exception {
  Realms.initialize(BridgeHost.dimensions);
  work=Files.createTempDirectory(run,"session-");world=work.resolve("world");
  if(!source.isEmpty()){Path snapshot=Path.of(source).resolve("wbmc");if(Files.isRegularFile(snapshot.resolve("wb-base.gz"))) {
   copy(snapshot,world);
   Realms.read(world);
   try(var in=new DataInputStream(new GZIPInputStream(Files.newInputStream(world.resolve("wb-base.gz"))))){Terrain.read(in);}
  }}
  net.minecraft.server.Main.wbmcStart(new String[]{"--nogui","--universe",work.toString(),"--world","world"});
  if(server==null)throw new IOException("Server didn't start");long limit=System.nanoTime()+TimeUnit.SECONDS.toNanos(100);
  while(!server.isReady()){if(!server.getRunningThread().isAlive()||System.nanoTime()>limit)throw new IOException("Server startup failed");Thread.sleep(50);}
 }
 private static void save(Path dir)throws Exception {
  server.saveEverything(true,true,true);Path next=Files.createTempDirectory(dir,".wbmc-"),old=dir.resolve("wbmc-old-"+UUID.randomUUID()),target=dir.resolve("wbmc");copy(world,next);
  try(var out=new DataOutputStream(new GZIPOutputStream(Files.newOutputStream(next.resolve("wb-base.gz"))))){Terrain.save(out);}
  Realms.save(next);
  if(Files.exists(target)){Files.move(target,old);}
  try{Files.move(next,target);}catch(IOException e){if(Files.exists(old))Files.move(old,target);throw e;}
  if(Files.exists(old))discard(old);
 }
 private static int viewDistance(int chunks)throws IOException {
  if(chunks<2 || chunks>32)throw new IllegalArgumentException("View distance outside 2..32");
  Path file=run.resolve("embedded.properties");
  var settings=new Properties();
  try(var reader=Files.newBufferedReader(file)){settings.load(reader);}
  settings.setProperty("view-distance",Integer.toString(chunks));
  Path temp=Files.createTempFile(run,"view-",".tmp");
  try {
   try(var writer=Files.newBufferedWriter(temp)){settings.store(writer,"Minecraft server properties");}
   Files.move(temp,file,StandardCopyOption.REPLACE_EXISTING,StandardCopyOption.ATOMIC_MOVE);
  } finally { Files.deleteIfExists(temp); }
  server.getPlayerList().setViewDistance(chunks); // PlayerList.setViewDistance updates all levels and online clients.
  return server.getPlayerList().getViewDistance();
 }
 public static int exchange(int op,byte[] data)throws Exception {
  if(op==1){open(new String(data,StandardCharsets.UTF_8));var start=new FutureTask<Integer>(() -> {Terrain.configure(server);return server.getPlayerList().getViewDistance();});server.execute(start);return start.get(30,TimeUnit.SECONDS);}
  if(op==4){if(server!=null){server.halt(false);server.getRunningThread().join(20000);if(server.getRunningThread().isAlive())throw new IOException("Server still stopping");}if(work!=null)discard(work);return 0;}
  if(op==7)return Mirrors.collect(data);
  if(op==11){server.execute(()->Diplomacy.apply(server,data));return 0;}
  if(op==8){server.execute(()->Mirrors.deliver(server,data));return 0;}
  var task=new FutureTask<Integer>(() -> {
   if(op==10 && data.length==1)return viewDistance(Byte.toUnsignedInt(data[0]));
   if(op==9)return Realms.update(server,data);
   if(op==2)return Terrain.update(server.overworld(),data);
   if(op==3){save(Path.of(new String(data,StandardCharsets.UTF_8)));return 0;}
   throw new IOException("Unknown op "+op);
  });
  server.execute(task);return task.get(60,TimeUnit.SECONDS);
 }
}
