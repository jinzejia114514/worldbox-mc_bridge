public final class Verify {
    public static void main(String[] args) throws Exception {
        Host.width=Host.depth=1024;
        Host.spawnX=Host.spawnZ=512;
        Host.spawnY=65;
        Host.registration="distant_horizons:msg\0wbmc:view\0wbmc:sound\0".getBytes();
        Host.dimensions=new byte[32768];
        java.util.Arrays.fill(Host.dimensions,(byte)120);
        Host.verifying=true;
        var out=System.out;
        if(Host.call(1,new byte[0])!=0) {
            java.nio.file.Files.lines(java.nio.file.Path.of("host.log")).forEach(out::println);
            System.exit(1);
        }
        out.println("PASS NeoForge registration, payloads, player batches, terrain saves, dimensions and stronghold");
        System.exit(0);
    }
}
