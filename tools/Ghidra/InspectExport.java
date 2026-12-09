// Inspect a named export in an already analyzed native DLL.
import ghidra.app.script.GhidraScript;
import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;

public class InspectExport extends GhidraScript {
    @Override public void run() throws Exception {
        DecompInterface decompiler = new DecompInterface();
        decompiler.openProgram(currentProgram);
        FunctionIterator functions = currentProgram.getFunctionManager().getFunctions(true);
        int matched = 0;
        while (functions.hasNext()) {
            Function function = functions.next();
            if (!function.getName().equalsIgnoreCase("ControlMonitoring")) continue;
            matched++;
            DecompileResults result = decompiler.decompileFunction(function, 30, monitor);
            if (result.decompileCompleted() && result.getDecompiledFunction() != null) {
                String code = result.getDecompiledFunction().getC();
                println("EXPORT_DECOMPILED name=" + function.getName() + " address=" + function.getEntryPoint() + " characters=" + code.length());
                println(code.substring(0, Math.min(code.length(), 4000)));
            }
        }
        println("EXPORT_SUMMARY functions=" + matched);
        decompiler.dispose();
    }
}
