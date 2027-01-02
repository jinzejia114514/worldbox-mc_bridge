package local.wbmc;

import java.io.IOException;
import java.nio.file.*;
import java.nio.file.attribute.BasicFileAttributes;
import static java.nio.file.LinkOption.NOFOLLOW_LINKS;

// Called only during client startup, before DH opens its multiplayer databases.
final class DhCache {
    static boolean directory(Path path) throws IOException {
        var a=Files.readAttributes(path,BasicFileAttributes.class,NOFOLLOW_LINKS);
        return a.isDirectory() && !a.isSymbolicLink() && !a.isOther();
    }

    static int clean(Path game) throws IOException {
        Path root=game.resolve("Distant_Horizons_server_data");
        if(!Files.exists(root,NOFOLLOW_LINKS) || !directory(root))return 0;
        class Cleanup extends SimpleFileVisitor<Path> {
            int files;
            @Override public FileVisitResult preVisitDirectory(Path dir,BasicFileAttributes a) {
                // Windows junctions may be both directories and reparse points.
                return a.isOther() || a.isSymbolicLink() ? FileVisitResult.SKIP_SUBTREE : FileVisitResult.CONTINUE;
            }
            @Override public FileVisitResult visitFile(Path path,BasicFileAttributes a) throws IOException {
                if(a.isRegularFile() && !a.isOther() && !a.isSymbolicLink() && Files.deleteIfExists(path))files++;
                return FileVisitResult.CONTINUE;
            }
            @Override public FileVisitResult postVisitDirectory(Path dir,IOException ex) throws IOException {
                if(ex!=null)throw ex;
                try {Files.deleteIfExists(dir);} catch(DirectoryNotEmptyException retained) { /* links */ }
                return FileVisitResult.CONTINUE;
            }
        }
        var cleanup=new Cleanup();
        Files.walkFileTree(root,cleanup);
        return cleanup.files;
    }
}
