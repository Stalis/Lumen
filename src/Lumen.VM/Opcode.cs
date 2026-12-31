namespace Lumen.VM;

public enum Opcode
{
    /// <summary>Dst = Constant</summary>
    LoadConst,

    /// <summary>Dst = A</summary>
    Copy,

    /// <summary>Dst = -A</summary>
    Neg,

    /// <summary>Dst = A + B</summary>
    Add,

    /// <summary>Dst = A - B</summary>
    Sub,

    /// <summary>Dst = A * B</summary>
    Mul,

    /// <summary>Dst = A / B (truncating)</summary>
    Div,

    /// <summary>Dst (bool) = A == B</summary>
    Eq,

    /// <summary>Dst (bool) = A != B</summary>
    Ne,

    /// <summary>Dst (bool) = A &lt; B</summary>
    Lt,

    /// <summary>Dst (bool) = A &lt;= B</summary>
    Le,

    /// <summary>Dst (bool) = A &gt; B</summary>
    Gt,

    /// <summary>Dst (bool) = A &gt;= B</summary>
    Ge,

    /// <summary>Sets pc = Constant.</summary>
    Jump,

    /// <summary>If A == 0, sets pc = Constant.</summary>
    JumpIfFalse,

    /// <summary>Dst = square root of A.</summary>
    Sqrt,

    /// <summary>Writes A and a newline to the output (built-in <c>print</c>).</summary>
    Print,

    /// <summary>Evaluates a doctest-style check (Constant encodes kind/fatal/hasMsg; A/B operands; Args holds optional tolerance/message).</summary>
    TestCheck,

    /// <summary>Evaluates an error-union expectation (Constant encodes kind/fatal/hasMsg; A is error union; CapturedNames holds expected tags; Args holds optional message).</summary>
    TestErrorCheck,

    /// <summary>Dst = Functions[Constant](Args...)</summary>
    Call,

    /// <summary>Dst = ExternFunctions[Constant](Args...)</summary>
    CallExtern,

    /// <summary>Returns A to the caller.</summary>
    Ret,

    /// <summary>Returns from a function without a value.</summary>
    RetVoid,

    /// <summary>Dst = handle of a new zeroed struct with Constant fields.</summary>
    NewStruct,

    /// <summary>Dst = A.field[Constant]</summary>
    LoadField,

    /// <summary>A.field[Constant] = B</summary>
    StoreField,

    /// <summary>Dst = handle of a fresh copy of the struct A refers to.</summary>
    CopyStruct,

    /// <summary>Dst = handle of a new zeroed array with Constant elements.</summary>
    NewArray,

    /// <summary>Dst = A[B] (bounds-checked against array length).</summary>
    LoadIndex,

    /// <summary>A[B] = Dst (bounds-checked against array length).</summary>
    StoreIndex,

    /// <summary>Dst = handle of a deep copy of the array A refers to.</summary>
    CopyArray,

    /// <summary>Dst = error union Ok value; Constant == 1 when payload is in A, 0 for !void.</summary>
    MakeOk,

    /// <summary>Dst = error union error holding string message in A.</summary>
    MakeErr,

    /// <summary>Dst = copy of error union A (deep-copying struct/array payloads).</summary>
    CopyErrorUnion,

    /// <summary>Dst (bool) = true when error union A holds an error.</summary>
    IsError,

    /// <summary>Dst (T) = Ok payload of error union A (deep-copied if struct/array).</summary>
    UnwrapOk,

    /// <summary>Dst (string) = error message string index of error union A.</summary>
    UnwrapErr,

    BoxInterface,
    CopyInterface,
    CallInterface,

    /// <summary>Dst (type) = Types[Constant].</summary>
    LoadType,

    /// <summary>Dst (type) = host.CreateType(Constant, CapturedNames, Args).</summary>
    MakeType,

    /// <summary>Dst = metadata property or method call Method on type A with Args.</summary>
    TypeQuery,

    /// <summary>Destroys the value in A according to its register type (calls deinit if present, drops fields/elements, frees arena entry).</summary>
    Drop,

    /// <summary>Dst = handle of a new 1-slot arena cell initialized with A.</summary>
    NewRef,

    /// <summary>Dst = value stored in 1-slot arena cell A.</summary>
    LoadRef,

    /// <summary>1-slot arena cell A = B.</summary>
    StoreRef,

    /// <summary>Overwrites struct/array arena entry A with temporary arena entry B, dropping A's old contents and freeing B.</summary>
    StoreArena,

    /// <summary>Dst = ref handle pointing to field Constant of struct A.</summary>
    NewFieldRef,

    /// <summary>Dst = ref handle pointing to element B of array A.</summary>
    NewIndexRef,

    /// <summary>Dst (shared T) = new control block (strong=1, weak=0) wrapping A.</summary>
    NewShared,

    /// <summary>Dst (weak T) = weak handle to control block A (weak+=1).</summary>
    MakeWeak,

    /// <summary>Increments strong (if shared) or weak (if weak) count of A; Dst = A.</summary>
    Retain,

    /// <summary>Dst = inner handle of shared control block A (checks strong &gt; 0 and alive).</summary>
    UnwrapShared,

    /// <summary>Dst (!shared T) = Ok(A) with strong+=1 if strong &gt; 0, else Err(WeakError.Expired).</summary>
    UpgradeWeak,

    /// <summary>Allocates a dynamic heap buffer of A uninitialized slots; Constant == 1 wraps in AllocError!, 0 returns RawBuffer directly.</summary>
    AllocBuffer,

    /// <summary>Dst (usize) = capacity of buffer A.</summary>
    BufferCapacity,

    /// <summary>Initializes uninitialized slot B of buffer A with Args[0]; sets Dst = A when Constant == 1 (SlotInit).</summary>
    BufferInitAt,

    /// <summary>Moves value out of initialized slot B of buffer A into Dst and marks slot B uninitialized.</summary>
    BufferTakeAt,

    /// <summary>Drops initialized slot B of buffer A and marks it uninitialized; sets Dst = A when Constant == 1 (SlotDeinit).</summary>
    BufferDeinitAt,

    /// <summary>Dst (&amp;T / &amp;mut T) = borrow of initialized slot B of buffer A.</summary>
    BufferGet,

    /// <summary>Frees buffer A (verifying no initialized NeedsDrop slots remain).</summary>
    BufferDealloc,

    /// <summary>Dst = inner handle/ref of initialized Slot&lt;T&gt; A.</summary>
    UnwrapSlot,
}
