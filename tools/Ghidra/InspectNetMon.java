// Inspect references to socket APIs in IDM's locally installed network-monitor DLL.
import ghidra.app.script.GhidraScript;
import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.program.model.address.Address;
import ghidra.program.model.listing.Function;
import ghidra.program.model.symbol.Reference;
import ghidra.program.model.symbol.ReferenceIterator;
import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;

public class InspectNetMon extends GhidraScript {
    private final Map<String, Function> found = new LinkedHashMap<>();
    private void collect(Address address, String marker, int depth) throws Exception {
        if (depth > 2) return;
        ReferenceIterator refs = currentProgram.getReferenceManager().getReferencesTo(address);
        int count = 0;
        while (refs.hasNext() && count++ < 25) {
            Reference ref = refs.next();
            Function function = currentProgram.getFunctionManager().getFunctionContaining(ref.getFromAddress());
            if (function != null) {
                String key = function.getEntryPoint().toString();
                if (!found.containsKey(key)) {
                    found.put(key, function);
                    println("DLL_XREF marker=" + marker + " function=" + function.getName() + " address=" + key);
                }
            } else collect(ref.getFromAddress(), marker, depth + 1);
        }
    }
    @Override public void run() throws Exception {
        for (String marker : new String[] { "WS2_32.dll", "connect", "recv", "send", "WSARecv", "WSASend" }) {
            Address next = currentProgram.getMemory().getMinAddress();
            for (int i = 0; i < 8 && next != null; i++) {
                Address address = currentProgram.getMemory().findBytes(next, marker.getBytes(StandardCharsets.US_ASCII), null, true, monitor);
                if (address == null) break;
                collect(address, marker, 0);
                next = address.next();
            }
        }
        DecompInterface decompiler = new DecompInterface();
        decompiler.openProgram(currentProgram);
        int count = 0;
        for (Function function : found.values()) {
            if (count++ >= 4) break;
            DecompileResults result = decompiler.decompileFunction(function, 30, monitor);
            if (result.decompileCompleted() && result.getDecompiledFunction() != null) {
                String code = result.getDecompiledFunction().getC();
                println("DLL_DECOMPILED function=" + function.getName() + " address=" + function.getEntryPoint() + " characters=" + code.length());
                println(code.substring(0, Math.min(code.length(), 3000)));
            }
        }
        println("DLL_SUMMARY functions_with_references=" + found.size());
        decompiler.dispose();
    }
}
