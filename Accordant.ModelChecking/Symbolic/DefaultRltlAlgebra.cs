namespace Microsoft.Accordant.ModelChecking.Symbolic
{
    /// <summary>Default <see cref="RltlAlgebra{TPred}"/> over <see cref="IStatePredicate"/>.</summary>
    public static class RltlAlgebra
    {
        /// <summary>
        /// Default RLTL algebra over <see cref="IStatePredicate"/>. Resolved
        /// on each access through <see cref="StatePropEbaProvider.Default"/>.
        /// </summary>
        public static RltlAlgebra<IStatePredicate> Default
            => new RltlAlgebra<IStatePredicate>(StatePropEbaProvider.Default);
    }
}
