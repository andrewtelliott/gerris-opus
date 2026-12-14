import { useState } from "react";

interface Props {
  start: number;
}

export function Counter({ start }: Props) {
  const [count, setCount] = useState(start);
  return <button onClick={() => setCount(count + 1)}>{count}</button>;
}
